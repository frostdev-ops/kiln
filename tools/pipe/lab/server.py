# SPDX-License-Identifier: MIT
"""The server of one scenario: its folder made of parts, its starts and stops, what is kept of it; and the machine's room for it."""
import contextlib
import fcntl
import json
import os
from pathlib import Path
import re
import shutil
import socket
import subprocess
import sys
import time

from . import seen
from .judge import AGENT
from .play import Broken, Machine, NotDone, ServerGone, Stopped, OLD_AGENT

START_S = 180.0              # a first start without a snapshot takes the game 2 minutes
AGENT_S = 20.0               # after the mods are loaded, the agent has said something by then
LAB_GB = 3.0                 # what one server takes, with some air (1.8 to 2.4 GB measured)
CORES_A_LAB = 3              # 1.4 to 2.2 measured
ROOM_S = 900.0               # how long a scenario waits for its turn on this machine
PORTS = range(37000, 37200, 2)
PORTS_HELD = Path(f"/tmp/kiln-lab-ports-{os.getuid()}")  # one for the whole machine: ports are, whatever folders a runner uses
KEEPER = Path(__file__).with_name("keeper.py")
CONTROL = "a control channel for bots"
LOADED = re.compile(r"\[host\] mods: (\d+) loaded, (\d+) failed, (\d+) skipped(?:; load order: (.*))?")
STAMP = re.compile(r"\[kiln\] (Kiln \S+) starting")
IMAGE = re.compile(r"game image: .*sha256=([0-9a-f]{64})")
NO_PORT = re.compile(r"net: lab transport: (.*)")  # kiln.net could not open the lab port
OURS = ("PIPE_", "KILN_", "PYTHON", "WINE")


def memory():
    """(total, available) in GB."""
    got = dict(re.findall(r"^(\w+):\s+(\d+) kB", Path("/proc/meminfo").read_text(), re.M))
    return int(got["MemTotal"]) / 1e6, int(got["MemAvailable"]) / 1e6


def foreign(mine, most=5):
    """The largest processes of this machine that are not ours: [{name, mb}]."""
    out, page = [], os.sysconf("SC_PAGE_SIZE")
    for d in os.listdir("/proc"):
        if d.isdigit() and int(d) not in mine:
            try:
                rss = int(Path(f"/proc/{d}/statm").read_text().split()[1]) * page
                out.append((rss, Path(f"/proc/{d}/comm").read_text().strip()))
            except (OSError, IndexError):
                pass
    return [dict(name=n, mb=round(r / 1e6)) for r, n in sorted(out, reverse=True)[:most]]


class Room:
    """This machine's room for labs. Slots and ports are files with a lock, so they are free again as soon as a runner is gone."""

    def __init__(self, folder, slots=None, start_s=None):
        self.folder, self.start_s = Path(folder), start_s or START_S
        cores = float(os.environ.get("PIPE_CORES") or len(os.sched_getaffinity(0)))
        ram = float(os.environ.get("PIPE_RAM_GB") or max(memory()[0] - 4, LAB_GB))
        self.slots = slots or max(1, int(min(cores // CORES_A_LAB, ram // LAB_GB)))
        self.folder.mkdir(parents=True, exist_ok=True)

    @staticmethod
    def _try(file):
        f = open(file, "a")
        try:
            fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
            return f
        except BlockingIOError:
            f.close()
            return None

    @contextlib.contextmanager
    def slot(self, say, stop_asked, seconds=ROOM_S):
        """A place for one server, held for its whole life."""
        end, told, f = time.monotonic() + seconds, False, None
        while f is None:
            f = next((g for n in range(self.slots) if (g := self._try(self.folder / f"slot-{n}"))), None)
            if f:
                break
            if not told:
                say(f"all {self.slots} places for a server on this machine are taken, waiting for one")
                told = True
            if stop_asked():
                raise Stopped("stopped while it waited for its turn")
            if time.monotonic() > end:
                raise Machine(f"no place for a server became free on this machine within {seconds / 60:.0f} min")
            time.sleep(0.2)
        try:
            yield
        finally:
            f.close()

    @contextlib.contextmanager
    def ports(self):
        """(query port, lab port): a pair that nobody has open and no other lab holds."""
        PORTS_HELD.mkdir(mode=0o700, exist_ok=True)
        for q in PORTS:
            f = self._try(PORTS_HELD / str(q))
            if f and _free(q) and _free(q + 1):
                try:
                    yield q, q + 1
                finally:
                    f.close()
                return
            if f:
                f.close()
        raise Machine(f"no free pair of UDP ports from {PORTS.start} to {PORTS.stop} on this machine")

    def memory(self, seconds=60.0):
        """Waits a while for enough free memory. A server that starts without it only shows how a server dies of that."""
        end = time.monotonic() + seconds
        while (free := memory()[1]) < LAB_GB:
            if time.monotonic() > end:
                raise Machine(f"only {free:.1f} GB of memory are free on this machine, a server needs {LAB_GB:.0f}; "
                              f"largest: {', '.join(f'{p['name']} {p['mb']} MB' for p in foreign(set()))}")
            time.sleep(1)
        return free


def _free(port):
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
        try:
            s.bind(("0.0.0.0", port))
            return True
        except OSError:
            return False


class Keeper:
    """The process that holds the server (keeper.py). When this runner dies, the keeper ends the server."""

    def __init__(self, cmd, cwd, env, out, after, grace_s):
        spec = dict(cmd=[str(c) for c in cmd], cwd=str(cwd), out=str(out), after=after and [str(c) for c in after], grace_s=grace_s)
        self.p = subprocess.Popen([sys.executable, "-I", str(KEEPER), json.dumps(spec)], env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  text=True, start_new_session=True)
        first = self._line()
        self.end = first if "ended" in first else None
        self.pid = first.get("pid")

    def _line(self):
        text = self.p.stdout.readline()
        try:
            return json.loads(text)
        except ValueError:
            self.p.wait()
            return dict(ended=None, how="lost", why=f"the process that holds the server ended (code {self.p.returncode})", cpu_s=0, peak_mb=0, left=0)

    def ended(self):
        """None while the server lives, else how it ended."""
        import select
        if self.end is None and select.select([self.p.stdout], [], [], 0)[0]:
            self._finish()
        return self.end

    def _finish(self):
        self.end = self._line()
        self.p.stdin.close()
        self.p.wait()
        self.p.stdout.close()

    def tell(self, word):
        """stop or kill, and waits until nothing of the server is left."""
        if self.end is None:
            with contextlib.suppress(BrokenPipeError):
                self.p.stdin.write(word + "\n")
                self.p.stdin.flush()
            self._finish()
        return self.end


class Parted:
    """The parts one scenario is put together from."""

    def __init__(self, game, wine, prefix, runtime, mods, snapshot=None, world=None, tools=()):
        self.game, self.wine, self.prefix, self.runtime = game, wine, prefix, runtime
        self.mods, self.snapshot, self.world, self.tools = mods, snapshot, world, tuple(tools)

    def all(self):
        return [p for p in (self.game, self.wine, self.prefix, self.runtime, *self.mods.values(), self.snapshot, self.world, *self.tools) if p]

    def told(self):
        return {p.kind if p.kind != "labmods" else f"labmods/{p.key.split('@')[0]}": f"{p.key} {p.digest[:16]}" for p in self.all()}


class Bench:
    """One scenario's server: laid out once, started once or several times."""

    def __init__(self, scenario, record, parted, parts, room, folder, evidence, ports, say, grace_s=60.0):
        self.scenario, self.record, self.parted, self.parts, self.room = scenario, record, parted, parts, room
        self.folder, self.prefix, self.evidence, self.ports, self.say = Path(folder) / "server", Path(folder) / "prefix", Path(evidence), ports, say
        self.worlds = Path(folder) / "worlds"
        self.keeper, self.grace_s, self.clean, self.stopping = None, grace_s, True, False
        self.cpu_s, self.peak_mb, self.out, self.stats = 0.0, 0, set(), []

    # ---- its folder ----
    def look(self, when):
        """Every part is what its manifest says, or the run is INFRA."""
        for p in self.parted.all():
            self.parts.check(p, when)

    def lay_out(self):
        self.look("before the start")
        p, k = self.parted, self.folder / "kiln"
        self.parts.lay(p.game, self.folder, copy=["*.kfc"])
        self.parts.lay(p.runtime, self.folder)
        for t in p.tools:
            self.parts.lay(t, self.folder)
        self.parts.lay(p.prefix, self.prefix, copy=["*"])
        if p.snapshot:
            self.parts.lay(p.snapshot, k / "data/boot-gamedata" / p.snapshot.key.split("@")[0])
        if p.world:
            self.parts.lay(p.world, self.folder / "savegame", copy=["*"])
        (self.folder / "logs").mkdir(exist_ok=True)
        q, lab = self.ports
        self.put("enshrouded_server.json", dict(name=f"lab {self.scenario.id}", saveDirectory="./savegame", logDirectory="./logs", ip="127.0.0.1", queryPort=q,
                                                slotCount=max(4, len(self.scenario.players)), voiceChatMode="Proximity", enableVoiceChat=False, enableTextChat=True))
        self.put("kiln/config/network.json", dict(labPort=lab))
        had = seen_json(self.folder / "kiln/kiln.json")
        self.put("kiln/kiln.json", {**had, "server": {**had.get("server", {}), "policy": "any"}})
        for rel, content in self.scenario.config.items():
            self.put(rel, content)
        self.put_mods(())

    def put(self, rel, content):
        """Writes a file of the lab's own. It takes the place of a link to a part's file and never writes through it."""
        path = (self.folder / rel).resolve()
        if not path.is_relative_to(self.folder.resolve()):
            raise Broken(f"{rel!r} is outside the server's folder")
        path.parent.mkdir(parents=True, exist_ok=True)
        tmp = path.with_name(path.name + ".new")
        tmp.write_text(content if isinstance(content, str) else json.dumps(content, indent=1) + "\n", encoding="utf-8")
        os.replace(tmp, path)

    def put_mods(self, without):
        """Exactly the scenario's mods, except those that are left out this time."""
        self.out = set(without)
        for mod, part in self.parted.mods.items():
            to = self.folder / "kiln/mods" / mod
            shutil.rmtree(to, ignore_errors=True)
            if mod not in self.out:
                self.parts.lay(part, to, copy=["*"])  # small, and a probe may write into a mod's folder

    # ---- a start ----
    def env(self):
        """The server sees none of the runner's own settings."""
        env = {k: v for k, v in os.environ.items() if not k.startswith(OURS) and k != "DISPLAY"}
        return {**env, "WINEPREFIX": str(self.prefix), "WINEDEBUG": "-all", "WINEDLLOVERRIDES": "mshtml=;dinput8=n,b;winedbg.exe=d",
                "WAYLAND_DISPLAY": "kiln-no-display"}

    def start(self, lab):
        """Starts the server and waits until the world runs, the mods are loaded and the control channel answers."""
        n = self.record.start + 1
        self.keep(n - 1)
        free = self.room.memory()
        self.record.health.setdefault("starts", []).append(dict(start=n, free_gb=round(free, 1), load=round(os.getloadavg()[0], 1), foreign=foreign({os.getpid()})))
        self.clean = self.stopping = False
        wine, began = self.parted.wine.files, time.monotonic()
        lab.agent, lab.counted = AGENT in self.scenario.mods and AGENT not in self.out, None
        lab.attach(self.folder, n)
        self.keeper = Keeper([wine / "bin/wine", "./enshrouded_server.exe"], self.folder, self.env(), Path(self.evidence) / "server-output.txt",
                             [wine / "bin/wineserver", "-k"], self.grace_s)
        if self.keeper.pid is None:
            raise Machine(f"the server could not be started: {self.keeper.end.get('why')}")
        lab.event("server.started", pid=self.keeper.pid)
        lab.doing = "it came up" if n == 1 else "it came up again"
        self.wait_ready(lab, began)
        lab.settled(time.monotonic() - began)

    def wait_ready(self, lab, began):
        mods = [m for m in self.scenario.mods if m not in self.out]
        channel = any(m in mods for m in (AGENT, OLD_AGENT))
        want = {"world.running", "mods.done"} | ({"channel.open"} if channel else set())
        loaded_at = None
        while True:
            lab.turn()
            log = self.record.live.text
            self.check_identity(log)
            if "mods.done" in lab.told:
                self.check_mods(log, mods)
                loaded_at = loaded_at or time.monotonic()
            if want <= lab.told and (not lab.agent or AGENT not in mods or lab.agent_spoke):
                break
            if loaded_at and AGENT in mods and not lab.agent_spoke and "world.running" in lab.told and time.monotonic() - loaded_at > AGENT_S:
                raise Broken(f"the mod {AGENT} is loaded but writes no events into kiln/data/{AGENT}/events.jsonl")
            if time.monotonic() - began > self.room.start_s:
                missing = ", ".join(sorted(want - lab.told)) or "the agent's first event"
                raise ServerGone(f"the server did not come up within {self.room.start_s:.0f} s; it did not get to: {missing}")
        self.check_identity(self.record.live.text, all_of_it=True)
        if channel:
            lab.connect(self.ports[1])
        for row in self.scenario.rows:
            state = next((c for c in (seen_json(self.folder / "kiln/state/capabilities.json").get("capabilities") or []) if c["name"] == row), None)
            if not state or state["state"] != "available":
                raise NotDone(f"the scenario needs the capability row {row}, and it is {state['state'] + ': ' + state['reasonText'] if state else 'absent'}")

    def check_identity(self, log, all_of_it=False):
        """The server that runs is the one that was meant: Kiln's own stamp and the game's hash against the parts. all_of_it: both must have been told."""
        for pattern, part, fact in ((STAMP, self.parted.runtime, "stamp"), (IMAGE, self.parted.game, "exe_sha256")):
            got, want = pattern.search(log), part.facts.get(fact)
            if got and want and got[1] != want:
                raise Machine(f"a mix-up: {part.name} should be {want}, and the server says it is {got[1]}")
            if want and not got and all_of_it:
                raise Machine(f"nobody can say what ran: {part.name} should be {want}, and kiln.log does not tell its {fact}")
        if m := NO_PORT.search(log):
            raise Machine(f"the server could not open the lab port {self.ports[1]}: {m[1]}")

    def check_mods(self, log, mods):
        m = LOADED.search(log)
        order = [x.strip() for x in (m[4] or "").split(",")] if m else []
        for mod in mods:
            if m and m[4] is not None and mod not in order:
                why = next((x for x in log.splitlines() if mod in x and x.startswith(("[E", "[W"))), "kiln.log does not say why")
                raise Broken(f"the lab mod {mod} did not load: {why[:300]}")

    def alive(self):
        """Whether the server's process is there. One that something outside killed is the machine's fault."""
        end = self.keeper.ended() if self.keeper else dict(ended=None, how="not started")
        if end is None:
            return True
        if not self.stopping and end["how"] == "itself" and end["ended"] in (-9, 137):
            raise Machine("the server was killed from outside: the machine ran out of memory, or somebody did it")
        if end["how"] == "lost":
            raise Machine(end["why"])
        return False

    # ---- a stop ----
    def stop(self, lab, how="stop"):
        """Ends the server. True when it did so by itself, as asked."""
        if not self.keeper:
            return self.clean
        already = self.keeper.ended()
        if not already and how == "stop":
            lab.count_steps()
        self.stopping = True
        lab.detach()
        end = self.keeper.tell(how)
        self.keeper = None
        self.cpu_s, self.peak_mb = self.cpu_s + end["cpu_s"], max(self.peak_mb, end["peak_mb"])
        lab.read()
        lab.event("server.ended", code=end["ended"], how=end["how"])
        self.clean = not already and end["how"] == how
        if already:
            self.say(f"the server had ended by itself (code {end['ended']})")
        elif not self.clean:
            self.say(f"the server did not end when asked and was killed after {self.grace_s:.0f} s")
        return self.clean

    def restart(self, lab, end="stop", without=(), config=None, back_to=None):
        if not self.stop(lab, end):
            raise NotDone("the server did not end by itself when asked, so its world is not what a stop leaves")
        self.look("after a stop")
        self.keep_world(self.record.start)
        if back_to is not None:
            self.back_to(back_to)
        self.put_mods(without)
        for rel, content in (config or {}).items():
            self.put(rel, content)
        self.start(lab)
        lab.everybody(first=False)
        return dict(start=self.record.start)

    WORLD = ("savegame", "kiln/data")  # the world is the game's file and what Kiln keeps about it

    def keep_world(self, n):
        """A copy of the world as start n left it, when a later step goes back to it."""
        if n in {s["fields"].get("back_to") for s in self.scenario.steps}:
            for rel in self.WORLD:
                if (self.folder / rel).is_dir():
                    shutil.copytree(self.folder / rel, self.worlds / f"start-{n}" / rel, ignore=shutil.ignore_patterns("boot-gamedata", AGENT))

    def back_to(self, n):
        kept = self.worlds / f"start-{n}"
        if not kept.is_dir():
            raise Broken(f"the world of start {n} was not kept: back_to must name an earlier start")
        for rel in self.WORLD:
            for p in (self.folder / rel).iterdir() if (self.folder / rel).is_dir() else ():
                if p.name not in ("boot-gamedata", AGENT):
                    shutil.rmtree(p) if p.is_dir() and not p.is_symlink() else p.unlink()
            if (kept / rel).is_dir():
                shutil.copytree(kept / rel, self.folder / rel, dirs_exist_ok=True)

    def keep(self, n):
        """Moves what start n left into the evidence, so that the next start writes new files."""
        if not n:
            return
        to = self.evidence / f"boot-{n}"
        to.mkdir(parents=True, exist_ok=True)
        for rel, name in (("kiln/logs/kiln.log", "kiln.log"), ("logs/enshrouded_server.log", "game.log"), (f"kiln/data/{AGENT}/events.jsonl", "events.jsonl"),
                          ("kiln/state/capabilities.json", "capabilities.json"), ("kiln/state/boot.json", "boot.json"),
                          ("kiln/logs/tick-stats.jsonl", "tick-stats.jsonl")):
            with contextlib.suppress(FileNotFoundError):
                os.replace(self.folder / rel, to / name)

    def close(self, lab):
        """Whatever happened: nothing runs any more, the evidence is kept."""
        if self.keeper:
            self.stop(lab, "kill")
        self.keep(self.record.start)
        self.record.live = None


def seen_json(path):
    try:
        got = json.loads(Path(path).read_text(encoding="utf-8"))
        return got if isinstance(got, dict) else {}
    except (OSError, ValueError):
        return {}

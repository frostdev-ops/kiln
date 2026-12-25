# SPDX-License-Identifier: MIT
"""The server of one scenario: its folder made of parts, its starts and stops, what is kept of it; and the machine's room for it."""
import contextlib
import fcntl
import json
import os
from pathlib import Path
import re
import secrets
import select
import shutil
import signal
import socket
import subprocess
import sys
import threading
import time
import zipfile

from . import seen
from .judge import AGENT
from .play import Broken, Machine, NotDone, ServerGone, Stopped, OLD_AGENT

START_S = 300.0              # a first start without a snapshot takes 2 to 3 minutes on a machine with other work
AGENT_S = 20.0               # after the mods are loaded, the agent has said something by then
ROWS_S = 15.0                # once the world runs, a capability row that will come is there by then
LAB_GB = 3.0                 # what one server takes, with some air (1.8 to 2.4 GB measured)
CORES_A_LAB = 3              # 1.4 to 2.2 measured
ROOM_S = 900.0               # how long a scenario waits for its turn on this machine
PORTS = range(23000, 23400, 2)   # below what the system gives out by itself (32768 and up)
PORTS_HELD = Path(f"/tmp/kiln-lab-ports-{os.getuid()}")  # one for the whole machine: ports are, whatever folders a runner uses
RIGHTS = ("canKickBan", "canAccessInventories", "canEditWorld", "canEditBase", "canExtendBase")
GROUPS = {"Admin": True, "Visitor": False}  # a bot of the group admin gets the first, one of least the second. Without groups the game lets everybody in as a guest
KEEPER = Path(__file__).with_name("keeper.py")
CRASH_MB = 64                # so much of a start's crash reports is kept, the newest first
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
        self.coming, self.count = 0, threading.Lock()  # servers that are starting and do not have their memory yet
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

    @contextlib.contextmanager
    def memory(self, stop_asked, seconds=60.0):
        """Waits a while for enough free memory, and holds it while a server starts. One that starts without it only shows how a server
        dies of that."""
        end = time.monotonic() + seconds
        while True:
            with self.count:
                free = memory()[1] - self.coming * LAB_GB
                if free >= LAB_GB:
                    self.coming += 1
                    break
            if stop_asked():
                raise Stopped("stopped while it waited for free memory")
            if time.monotonic() > end:
                raise Machine(f"only {max(free, 0):.1f} GB of memory are free on this machine, a server needs {LAB_GB:.0f}; "
                              f"largest: {', '.join(f'{p['name']} {p['mb']} MB' for p in foreign(set()))}")
            time.sleep(0.2)
        try:
            yield free
        finally:
            with self.count:
                self.coming -= 1


def _free(port):
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
        try:
            s.bind(("0.0.0.0", port))
            return True
        except OSError:
            return False


class Keeper:
    """The process that holds the server (keeper.py). When this runner dies, the keeper ends the server."""

    def __init__(self, cmd, cwd, env, out, after=None, grace_s=60.0):
        spec = dict(cmd=[str(c) for c in cmd], cwd=str(cwd), out=str(out), after=after and [str(c) for c in after], grace_s=grace_s, boss=os.getpid())
        self.p = subprocess.Popen([sys.executable, "-I", str(KEEPER), json.dumps(spec)], env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  bufsize=0, start_new_session=True)
        self.grace_s, self.rest, self.end = grace_s, b"", None
        first = self._line(60) or self._lost("did not begin within a minute")
        self.pid = first.get("pid")
        if "ended" in first:
            self._over(first)

    def _line(self, seconds):
        """The keeper's next line, or None when it says nothing for so long."""
        end = time.monotonic() + seconds
        while b"\n" not in self.rest:
            if not select.select([self.p.stdout], [], [], max(0, end - time.monotonic()))[0]:
                return None
            data = os.read(self.p.stdout.fileno(), 1 << 16)
            if not data:
                return self._lost(f"ended (code {self.p.wait()})")
            self.rest += data
        line, self.rest = self.rest.split(b"\n", 1)
        return json.loads(line)

    def _lost(self, how):
        self.p.kill()
        self.p.wait()
        return dict(ended=None, how="lost", why=f"the process that holds the server {how}", cpu_s=0, peak_mb=0, left=0, stuck=[])

    def ended(self):
        """None while the server lives, else how it ended."""
        if self.end is None and (got := self._line(0)):
            self._over(got)
        return self.end

    def _over(self, end):
        self.end = end
        self.p.stdin.close()
        self.p.wait()
        self.p.stdout.close()

    def tell(self, word):
        """stop or kill, and waits until nothing of the server is left."""
        if self.end is None:
            with contextlib.suppress(BrokenPipeError):
                self.p.stdin.write(word.encode() + b"\n")
            self._over(self._line(self.grace_s + 90) or self._lost("does not answer any more"))
        return self.end


def of_lab(pid, folder):
    """The name of a process that runs in a lab's folder or has it in its environment (WINEPREFIX), else None."""
    try:
        at = os.readlink(f"/proc/{pid}/cwd")
        if at == folder or at.startswith(folder + "/") or f"={folder}/".encode() in Path(f"/proc/{pid}/environ").read_bytes():
            return Path(f"/proc/{pid}/comm").read_text().strip()
    except OSError:  # it is gone, or somebody else's
        pass
    return None


def end_all(folder, seconds=10.0):
    """Ends whatever still belongs to a lab's folder, and returns the names of what was there. The keeper does this by itself; here is what
    is left when the keeper was killed. A process is looked at again through its handle, so that a number given anew never hits a stranger."""
    folder, was, end = str(folder), {}, time.monotonic() + seconds
    while found := {p: n for p in map(int, filter(str.isdigit, os.listdir("/proc"))) if p != os.getpid() and (n := of_lab(p, folder))}:
        was.update(found)
        if time.monotonic() > end:
            raise Machine(f"these processes of the lab in {folder} cannot be ended: {', '.join(f'{n} ({p})' for p, n in found.items())}")
        for pid in found:
            with contextlib.suppress(OSError):
                handle = os.pidfd_open(pid)
                try:
                    if of_lab(pid, folder):
                        signal.pidfd_send_signal(handle, signal.SIGKILL)
                finally:
                    os.close(handle)
        time.sleep(0.05)
    return sorted(was.values())


def wine_env(prefix):
    """What Wine is started with: none of the runner's own settings, no screen, and as the server image has it. Without fsync GE-Proton runs the
    game at a third of its speed. Ubuntu's Wine knows neither of the last two. The engine finds what a step started by its mark, so that one stays."""
    env = {k: v for k, v in os.environ.items() if k == "PIPE_MARK" or not k.startswith(OURS) and k != "DISPLAY"}
    return {**env, "WINEPREFIX": str(prefix), "WINEDEBUG": "-all", "WINEDLLOVERRIDES": "mshtml=;dinput8=n,b;winedbg.exe=d",
            "WAYLAND_DISPLAY": "kiln-no-display", "WINEFSYNC": "1", "PROTON_DISABLE_LSTEAMCLIENT": "1"}


def _packed_id(package):
    """The id of the mod in a .kiln package."""
    try:
        with zipfile.ZipFile(package) as z:
            return json.loads(z.read("kiln.mod.json").decode("utf-8-sig"))["id"]
    except (OSError, KeyError, ValueError, zipfile.BadZipFile) as exc:
        raise Broken(f"{package.name} is no .kiln package: {exc!r}") from None


def written_in_prefix(rel, size):
    """What Wine and Windows programs may write in a prefix: the registry, the user's folders, every small file. The rest is Wine's own, over a GB."""
    return not rel.startswith("drive_c/windows/") or size <= 65536


class Kiln:
    """A Kiln as it is installed, and the files that go with it and are in no release (tools)."""

    def __init__(self, runtime, tools=()):
        self.runtime, self.tools = runtime, tuple(tools)
        self.parts = (runtime, *self.tools)

    @property
    def files(self):
        return {f for p in self.parts for f in p.manifest["files"]}


class Parted:
    """The parts one scenario is put together from. kilns: name -> Kiln, those that its starts ask for by name ("this", "last"); empty for the
    game without Kiln."""

    def __init__(self, game, wine, prefix, kilns, mods, snapshot=None, world=None, now="this", more=()):
        """more: folders whose files go into the server's folder as they lie there, as an owner puts them (mods of other loaders, finished mods)."""
        self.game, self.wine, self.prefix, self.kilns = game, wine, prefix, kilns
        self.mods, self.snapshot, self.world, self.now, self.more = mods, snapshot, world, now, list(more)

    @property
    def kiln(self):
        """The Kiln of the start that runs, or comes next."""
        return self.kilns.get(self.now)

    def all(self):
        return [p for p in (self.game, self.wine, self.prefix, *(p for k in self.kilns.values() for p in k.parts), *self.mods.values(), self.snapshot, self.world, *self.more) if p]

    def told(self):
        more = {f"{name}/{p.kind}": p for name, k in self.kilns.items() if name != "this" for p in k.parts}
        both = {p.kind if p.kind not in ("labmods", "files") else f"{p.kind}/{p.key.split('@')[0]}": p for p in self.all() if p not in more.values()}
        return {name: f"{p.key} {p.digest[:16]}" for name, p in {**both, **more}.items()}


class Bench:
    """One scenario's server: laid out once, started once or several times."""

    def __init__(self, scenario, record, parted, parts, room, folder, evidence, ports, say, grace_s=60.0):
        self.scenario, self.record, self.parted, self.parts, self.room = scenario, record, parted, parts, room
        self.folder, self.prefix, self.evidence, self.ports, self.say = Path(folder) / "server", Path(folder) / "prefix", Path(evidence), ports, say
        self.worlds = Path(folder) / "worlds"
        self.keeper, self.grace_s, self.unclean, self.there = None, grace_s, "", set()
        self.cpu_s, self.peak_mb, self.out, self.stats = 0.0, 0, set(), []

    # ---- its folder ----
    def look(self, when):
        """Every part is what its manifest says, or the run is INFRA."""
        for p in self.parted.all():
            self.parts.check(p, when)

    def lay_out(self):
        self.look("before the start")
        p, k = self.parted, self.folder / "kiln"
        patched = any(f.startswith("mods/") for x in p.more for f in x.manifest["files"])  # by a loader that changes the game's data
        self.parts.lay(p.game, self.folder, copy=["*.kfc", *(["*.kfc_resources"] if patched else [])])
        if p.kiln:
            self.lay_kiln()
        self.parts.lay(p.prefix, self.prefix, copy=written_in_prefix)
        if p.snapshot:
            self.parts.lay(p.snapshot, k / "data/boot-gamedata" / p.snapshot.key.split("@")[0])
        if p.world:
            self.parts.lay(p.world, self.folder / "savegame", copy=["*"])
        (self.folder / "logs").mkdir(exist_ok=True)
        q, lab = self.ports
        self.put("enshrouded_server.json", dict(name=f"lab {self.scenario.id}", saveDirectory="./savegame", logDirectory="./logs", ip="127.0.0.1", queryPort=q,
                                                slotCount=max(4, len(self.scenario.players)), voiceChatMode="Proximity", enableVoiceChat=False, enableTextChat=True,
                                                userGroups=[dict(name=name, password=secrets.token_hex(8), **{r: may for r in RIGHTS}, reservedSlots=0) for name, may in GROUPS.items()]))
        self.brought()  # a package that is none is found before a server starts
        self.put_mods(())
        if not p.kiln:
            return
        self.put("kiln/config/network.json", dict(labPort=lab))
        self.open_to_bots()
        for rel, content in self.scenario.config.items():
            self.put(rel, content)

    def open_to_bots(self):
        """The one setting of a lab: players without Kiln may join."""
        had = seen_json(self.folder / "kiln/kiln.json")
        self.put("kiln/kiln.json", {**had, "server": {**had.get("server", {}), "policy": "any"}})

    def lay_kiln(self):
        kiln = self.parted.kiln
        self.parts.lay(kiln.runtime, self.folder, copy=["kiln/*.json", "kiln/config/*"])  # Kiln writes its settings itself
        for t in kiln.tools:
            self.parts.lay(t, self.folder)

    def change_kiln(self, name, over=False):
        """Another Kiln takes the place of the one that ran, as Kiln's updaters do it: its files go, the new ones come. The settings (kiln.json and
        config/), the world, the mods and what Kiln keeps about them stay. over: as an owner does it who unzips the server pack over the old one:
        what the new one has not stays there, and its kiln.json replaces the owner's."""
        if name not in self.parted.kilns:
            raise Broken(f"kiln = {name!r}: this scenario's starts have {', '.join(self.parted.kilns)}")
        if name == self.parted.now:
            return
        old, self.parted.now, kept = self.parted.kiln, name, []
        for rel in old.files | self.parted.kiln.files:
            path = self.folder / rel
            if over and rel not in self.parted.kiln.files:
                continue
            if path.is_file() or path.is_symlink():
                if not over and rel == "kiln/kiln.json" or rel.startswith("kiln/config/"):
                    kept.append((path, path.with_name(path.name + ".kept")))
                    os.replace(*kept[-1])
                else:
                    path.unlink()
        self.lay_kiln()
        for path, aside in kept:
            os.replace(aside, path)
        if over:
            self.open_to_bots()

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
        """Exactly the scenario's mods and the files that an owner puts there, except those that are left out this time."""
        self.out = set(without)
        for x in self.parted.more:
            name = x.key.rpartition("@")[0] or "files"
            if name in self.out and name in self.there:
                self.there.remove(name)
                self.take_away(x)
            elif name not in self.out and name not in self.there:  # else they are as the server left them
                self.there.add(name)
                self.parts.lay(x, self.folder, copy=["*"])  # a loader and a mod may write beside a mod
        for mod, part in self.parted.mods.items():
            to = self.folder / "kiln/mods" / mod
            shutil.rmtree(to, ignore_errors=True)
            if mod not in self.out:
                self.parts.lay(part, to, copy=["*"])  # small, and a probe may write into a mod's folder

    def take_away(self, part):
        """An owner's files go, and the folders that are empty then. What a server wrote beside them stays."""
        for rel, f in part.manifest["files"].items():
            if f["mode"] != "folder":
                (self.folder / rel).unlink(missing_ok=True)
        for folder in sorted({p for rel in part.manifest["files"] for p in Path(rel).parents if p != Path(".")}, key=lambda p: -len(p.parts)):
            with contextlib.suppress(OSError):
                (self.folder / folder).rmdir()

    # ---- a start ----
    def start(self, lab):
        """Starts the server and waits until the world runs, the mods are loaded and the control channel answers."""
        n = self.record.start + 1
        self.keep(n - 1)
        with self.room.memory(lab.stop_asked) as free:
            self.record.health.setdefault("starts", []).append(dict(start=n, kiln=self.parted.now if self.parted.kiln else "none", free_gb=round(free, 1), load=round(os.getloadavg()[0], 1), foreign=foreign({os.getpid()})))
            self.unclean = ""
            wine, began = self.parted.wine.files, time.monotonic()
            lab.agent, lab.counted = AGENT in self.scenario.mods and AGENT not in self.out, None
            lab.attach(self.folder, n)
            self.keeper = Keeper([wine / "bin/wine", "./enshrouded_server.exe"], self.folder, wine_env(self.prefix), Path(self.evidence) / "server-output.txt",
                                 [wine / "bin/wineserver", "-k"], self.grace_s)
            if self.keeper.pid is None:
                raise Machine(f"the server could not be started: {self.keeper.end.get('why')}")
            lab.event("server.started", pid=self.keeper.pid)
            lab.doing = "it came up" if n == 1 else "it came up again"
            self.wait_ready(lab, began)
            self.record.health["fsync"] = b"fsync: up and running" in (Path(self.evidence) / "server-output.txt").read_bytes()  # the Wine server says so
            lab.settled(time.monotonic() - began)

    def wait_ready(self, lab, began):
        mods = [m for m in self.scenario.mods if m not in self.out]
        channel = any(m in mods for m in (AGENT, OLD_AGENT))
        up, looked, ran_at, off = {"world.running", "mods.done"} if self.parted.kiln else {"world.running"}, 0, None, ""
        want = up | ({"channel.open"} if channel else set())
        while True:
            lab.turn()
            log = self.record.live.text
            if len(log) != looked:
                looked = len(log)
                self.check_identity(log)
                if "mods.done" in lab.told:
                    self.check_mods(log, mods)
            if up <= lab.told:
                ran_at = ran_at or time.monotonic()
                off = self.row_off()
                if want <= lab.told and not off and (not lab.agent or lab.agent_spoke):
                    break
                if off and time.monotonic() - ran_at > ROWS_S:  # said before a channel that does not open for this very reason
                    raise NotDone(off + (". That is the last release" if self.parted.now == "last" and self.parted.kiln else ""))
                if lab.agent and not lab.agent_spoke and time.monotonic() - ran_at > AGENT_S:
                    raise Broken(f"the mod {AGENT} is loaded but writes no events into kiln/data/{AGENT}/events.jsonl")
            if time.monotonic() - began > self.room.start_s:
                missing = ", ".join(sorted(want - lab.told)) or "the agent's first event"
                raise ServerGone(f"the server did not come up within {self.room.start_s:.0f} s; it did not get to: {missing}")
        self.check_identity(self.record.live.text, all_of_it=True)
        if channel:
            lab.connect(self.ports[1])

    def row_off(self):
        """The first capability row the scenario needs that is not there, in words, or ""."""
        have = {c["name"]: c for c in seen_json(self.folder / "kiln/state/capabilities.json").get("capabilities") or []} if self.scenario.rows else {}
        for row in self.scenario.rows:
            if row not in have:
                return f"the scenario needs the capability row {row}, and it is absent"
            if have[row]["state"] != "available":
                return f"the scenario needs the capability row {row}, and it is {have[row]['state']}: {have[row].get('reasonText', '')}"
        return ""

    def check_identity(self, log, all_of_it=False):
        """The server that runs is the one that was meant: Kiln's own stamp and the game's hash against the parts. all_of_it: both must have been told."""
        if not self.parted.kiln:  # the game alone has nobody who tells
            return
        now = self.record.health["starts"][-1]
        for pattern, part, fact in ((STAMP, self.parted.kiln.runtime, "stamp"), (IMAGE, self.parted.game, "exe_sha256")):
            got, want = pattern.search(log), part.facts.get(fact)
            if got:
                now[fact] = got[1]
            if got and want and got[1] != want:
                raise Machine(f"a mix-up: {part.name} should be {want}, and the server says it is {got[1]}")
            if want and not got and all_of_it:
                raise Machine(f"nobody can say what ran: {part.name} should be {want}, and kiln.log does not tell its {fact}")
        if m := NO_PORT.search(log):
            raise Machine(f"the server could not open the lab port {self.ports[1]}: {m[1]}")

    def check_mods(self, log, mods):
        """The scenario's mods are loaded, and no other but those that came with Kiln itself (a release brings kiln-admin)."""
        m = LOADED.search(log)
        if not m:
            return
        if m[4] is None:
            raise Machine("kiln.log does not say which mods are loaded: this Kiln writes its line about them in another way than this lab reads")
        order = [x for x in (x.strip() for x in m[4].split(",")) if x not in ("", "-")]
        self.record.health["starts"][-1]["mods"] = order
        for mod in mods:
            if mod not in order:
                why = next((x for x in log.splitlines() if mod in x and x.startswith(("[E", "[W"))), "kiln.log does not say why")
                raise Broken(f"the lab mod {mod} did not load: {why[:300]}")
        brought = {f.split("/")[2] for f in self.parted.kiln.runtime.manifest["files"] if f.startswith("kiln/mods/")} | self.brought()
        if strange := [x for x in order if x not in mods and x not in brought and x not in self.old_mods()]:
            raise Machine(f"mods are loaded that neither the scenario names nor Kiln brought: {', '.join(strange)}")

    def brought(self):
        """The ids of the Kiln mods among an owner's files, as folders and as .kiln packages."""
        found = {(p, f.split("/")[2]) for p in self.parted.more for f in p.manifest["files"] if f.startswith("kiln/mods/")}
        return {_packed_id(p.files / "kiln/mods" / name) if name.endswith(".kiln") else name for p, name in found}

    def old_mods(self):
        """The mods that the release before brought, when an update was unzipped over it."""
        return {f.split("/")[2] for k in self.parted.kilns.values() for f in k.runtime.manifest["files"] if f.startswith("kiln/mods/")}

    def alive(self):
        """Whether the server's process is there. Raises Machine when it is gone and that says nothing about the server."""
        end = self.keeper.ended() if self.keeper else dict(ended=None, how="not started")
        if end is None:
            return True
        self.not_its_fault(end)
        return False

    @staticmethod
    def not_its_fault(end):
        if end["how"] == "lost":
            raise Machine(end["why"])
        if end["how"] == "itself" and end["ended"] in (-9, 137):
            raise Machine("the server was killed from outside: the machine ran out of memory, or somebody did it")

    # ---- a stop ----
    def stop(self, lab, how="stop"):
        """Ends the server. `unclean` says afterwards what was not well about that. how = "stop": raises when it had ended already."""
        if not self.keeper:
            return
        if how == "stop" and not self.keeper.ended():
            lab.count_steps()
        lab.detach()
        end = self.keeper.tell(how)
        self.keeper = None
        self.cpu_s, self.peak_mb = self.cpu_s + end["cpu_s"], max(self.peak_mb, end["peak_mb"])
        lab.read()
        lab.event("server.ended", code=end["ended"], how=end["how"])
        if end["how"] == "forced":
            self.unclean = f"the server did not stop when it was asked and was killed after {self.grace_s:.0f} s"
        elif end["how"] == "stop" and end["ended"]:
            self.unclean = f"the server ended with code {end['ended']} when it was asked to stop, so it crashed on the way"
        if self.unclean:
            self.say(self.unclean)
        if end["stuck"]:
            raise Machine(f"processes of the server cannot be ended: {', '.join(end['stuck'])}")
        if how == "stop":
            self.not_its_fault(end)
            if end["how"] == "itself":
                raise ServerGone(f"the server ended by itself (code {end['ended']}) before it was asked to")
            lab.all_told()

    def restart(self, lab, end="stop", without=(), config=None, back_to=None, kiln=None, over=False, new=False, anyway=False):
        lab.there()
        self.stop(lab, end)
        if self.unclean and not anyway:
            raise NotDone(f"{self.unclean}. So its world is not what a stop leaves")
        if kiln:
            self.change_kiln(kiln, over)
        self.look("after a stop")
        self.keep_world(self.record.start)
        if new:
            self.empty_world()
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

    def empty_world(self):
        for rel in self.WORLD:
            for p in (self.folder / rel).iterdir() if (self.folder / rel).is_dir() else ():
                if p.name not in ("boot-gamedata", AGENT):
                    shutil.rmtree(p) if p.is_dir() and not p.is_symlink() else p.unlink()

    def back_to(self, n):
        kept = self.worlds / f"start-{n}"
        if not kept.is_dir():
            raise Broken(f"the world of start {n} was not kept: back_to must name an earlier start")
        self.empty_world()
        for rel in self.WORLD:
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
                          ("kiln/logs/tick-stats.jsonl", "tick-stats.jsonl"), ("kiln/state/eml.json", "eml.json"), ("kiln/state/shroudforge.json", "shroudforge.json"),
                          ("kiln/state/enshwick.json", "enshwick.json"), *((f"logs/{f.name}", "enshwick.log") for f in (self.folder / "logs").glob("enshwick_*.log"))):
            with contextlib.suppress(FileNotFoundError):
                os.replace(self.folder / rel, to / name)
        reports, room = self.folder / "kiln/crash-reports", CRASH_MB << 20
        for f in sorted((f for f in reports.rglob("*") if f.is_file()), key=lambda f: f.stat().st_mtime, reverse=True):
            if (room := room - f.stat().st_size) >= 0:
                (to / "crash-reports").mkdir(exist_ok=True)
                os.replace(f, to / "crash-reports" / f.name)
            else:
                f.unlink()

    def close(self, lab):
        """Whatever happened: nothing runs any more, the evidence is kept."""
        try:
            self.stop(lab, "kill")
        finally:
            try:
                if was := end_all(self.folder.parent):
                    self.say(f"ended what the server had left: {', '.join(was)}")
            finally:
                self.keep(self.record.start)
                self.record.live = None


def seen_json(path):
    try:
        got = json.loads(Path(path).read_text(encoding="utf-8"))
        return got if isinstance(got, dict) else {}
    except (OSError, ValueError):
        return {}

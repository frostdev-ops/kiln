# SPDX-License-Identifier: MIT
"""Runs a plan's steps on this machine: which one next, with how much, what its end means, and what is kept of it.

run_step() is the only place where a step is started. The sealed form (seal.py) replaces it and nothing else here.
"""
import dataclasses
import errno
import fcntl
import json
import os
import queue
import select
import shutil
import signal
import stat
import subprocess
import sys
import threading
import time
import traceback

import formats
import graph as graphs
import keys
import store as stores
from formats import PipeError, infra

HERE = os.path.dirname(os.path.abspath(__file__))
OVERSELL = 1.25          # so many times the cores are promised at most
MORE_MEMORY = 1.5        # after a memory limit
INFRA_TRIES = 3


# ---------------------------------------------------------------- one step

@dataclasses.dataclass
class View:
    """The folders a step may read. Every file in them is declared by the step; all of it is read only."""
    src: str       # its files of the repository, at their paths
    dep: str       # <step>/… : the outputs of each dependency
    inputs: str    # <name>/… : its files of each input folder


@dataclasses.dataclass
class Limits:
    cores: int              # its share: a promise, not enforced
    ram_gb: float           # enforced
    limit_s: float          # enforced
    env: dict               # the complete environment but for the PIPE_ paths, HOME and TMPDIR, which run_step sets for its own mounts
    caches: dict            # {name: folder}, writable
    log: str                # file that takes stdout and stderr, appended
    tmp: str                # empty folder for TMPDIR
    home: str               # empty folder for HOME
    report: str             # path for $PIPE_REPORT; the file does not exist yet
    stop: threading.Event   # set: end the step at once
    net: bool = False


@dataclasses.dataclass
class Ended:
    """How a step ended. After run_step returns, nothing it started is alive."""
    why: str                # exit | signal | limit (longer than limit_s) | memory (over ram_gb) | disk (full) | stopped | machinery
    exit: int | None        # the exit code; None if it did not end by itself
    signal: int = 0
    wall_s: float = 0.0
    cpu_s: float = 0.0
    peak_mb: int = 0
    left: int = 0           # processes that were still there when the step's own command had ended, and were ended
    undeclared: tuple = ()  # paths it tried to read that it does not declare, where that can be known
    note: str = ""          # one line for a person, for machinery above all


SEAL = "none"            # what a result says about how its step was run


def run_step(step, view, out, limits):
    """The one place where a step is started: graph.Step, View, an empty folder for outputs, Limits -> Ended.

    Not sealed: the step sees its declared files in its own folders and a clean environment, but nothing stops it from
    opening an absolute path. A process of its own (supervise.py) watches it and ends everything it started."""
    caches = f"{limits.tmp}/.cache-links"
    os.makedirs(caches)
    for name, folder in limits.caches.items():
        os.symlink(folder, f"{caches}/{name}")
    env = {**limits.env, "HOME": limits.home, "TMPDIR": limits.tmp, "PIPE_SRC": view.src, "PIPE_DEP": view.dep, "PIPE_IN": view.inputs,
           "PIPE_OUT": out, "PIPE_CACHE": caches, "PIPE_REPORT": limits.report}
    ram_mb = max(16, int(limits.ram_gb * 1024))
    # The watcher ends a step that is over its limit. The kernel's own limit lies a little higher, for what grows faster than
    # it looks: a kill by the kernel shows up in counters of the whole machine, which other people's jobs may read.
    prefix, scope = scope_command(ram_mb + max(ram_mb // 4, 256))
    env.setdefault("PIPE_MARK", os.urandom(8).hex())
    argv = [f"{view.src}/{step.run[0]}", *step.run[1:]]
    task = {"argv": argv, "cwd": view.src, "env": env, "log": limits.log, "limit_s": limits.limit_s, "ram_mb": ram_mb,
            "scope": scope, "disks": [out, limits.tmp]}
    p = subprocess.Popen([*prefix, sys.executable, "-I", "-S", f"{HERE}/supervise.py"], stdin=subprocess.PIPE,
                         stdout=subprocess.PIPE, stderr=subprocess.PIPE, start_new_session=True, env=_scope_env())
    said, errors, late, began = b"", b"", None, time.monotonic()
    try:
        p.stdin.write(json.dumps(task).encode() + b"\n")
        p.stdin.flush()
        streams = {p.stdout: "said", p.stderr: "errors"}
        while streams:
            for f in select.select(list(streams), [], [], 0.1)[0]:
                data = os.read(f.fileno(), 1 << 16)
                if not data:
                    del streams[f]
                elif f is p.stdout:
                    said += data
                else:
                    errors += data
            if limits.stop.is_set() and not p.stdin.closed:
                p.stdin.close()
            if late is None and (time.monotonic() - began > limits.limit_s + 60 or p.stdin.closed):
                late = time.monotonic() + 30
            if late and time.monotonic() > late:
                break  # the watcher itself hangs
    except BrokenPipeError:
        errors += p.stderr.read()
    finally:
        try:
            p.stdin.close()
        except BrokenPipeError:
            pass
        if late and time.monotonic() > late:
            p.kill()
        p.wait()
        p.stdout.close()
        p.stderr.close()
    try:
        return Ended(**json.loads(said))
    except ValueError:
        # the watcher died (somebody killed it, or the memory limit took it): end what it can no longer end
        if scope:
            subprocess.run(["systemctl", *(["--user"] if scope_kind() == "user" else []), "kill", "--signal=KILL", scope], env=_scope_env(),
                           stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30)
        left = sweep(env["PIPE_MARK"])
        why = "stopped" if limits.stop.is_set() else "machinery"
        text = errors.decode(errors="replace").strip().splitlines()
        return Ended(why, None, wall_s=round(time.monotonic() - began, 3), left=left,
                     note=f"the step's watcher ended without an answer (exit {p.returncode})" + (f": {text[-1]}" if text else ""))


_scopes = None


def scope_kind():
    """"user" or "system" where systemd can give a step its own scope with a memory limit, else "" (a container, for example)."""
    global _scopes
    if _scopes is None:
        _scopes = os.environ.get("PIPE_SCOPES", "auto")  # "none" switches them off
        if _scopes == "auto":
            _scopes = ""
            if shutil.which("systemd-run") and os.path.exists("/sys/fs/cgroup/cgroup.controllers"):
                kind = "system" if os.geteuid() == 0 else "user"
                r = subprocess.run([*_scope_words(kind), "-p", "MemoryMax=64M", "true"], env=_scope_env(), stdin=subprocess.DEVNULL,
                                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30)
                _scopes = kind if r.returncode == 0 else ""
        elif _scopes == "none":
            _scopes = ""
        elif _scopes not in ("user", "system"):
            raise PipeError(f"PIPE_SCOPES is {_scopes!r}, must be auto, none, user or system")
    return _scopes


def _scope_env():
    env = dict(os.environ)
    env.setdefault("XDG_RUNTIME_DIR", f"/run/user/{os.getuid()}")
    return env


def _scope_words(kind):
    words = ["systemd-run", "--scope", "--quiet", "--collect", *(["--user"] if kind == "user" else [])]
    with open("/proc/self/cgroup", encoding="utf-8") as f:
        path = next((line[3:].strip() for line in f if line.startswith("0::")), "")
    parts = path.split("/")
    if kind == "user":  # only what this user's own systemd manages has slices it can use
        parts = parts[next((i + 1 for i, x in enumerate(parts) if x.startswith("user@")), len(parts)):]
    slices = [x for x in parts if x.endswith(".slice")]
    if slices:  # stay under the limits the engine itself was started with
        words.append(f"--slice={slices[-1]}")
        try:
            with open(f"/sys/fs/cgroup{path}/cpu.weight", encoding="ascii") as f:
                words += ["-p", f"CPUWeight={int(f.read())}"]
        except (OSError, ValueError):
            pass
    return words


def scope_command(ram_mb):
    kind = scope_kind()
    if not kind:
        return [], ""
    name = f"{os.environ.get('PIPE_SCOPE_NAME', 'pipe-step-')}{os.getpid()}-{os.urandom(4).hex()}.scope"
    return [*_scope_words(kind), f"--unit={name}", "-p", f"MemoryMax={ram_mb}M", "-p", "MemorySwapMax=0", "--"], name


def sweep(mark):
    """Ends every process whose PIPE_MARK begins so. For the case that a step's watcher was killed, or engine and watcher at once."""
    import supervise
    count, needle = 0, f"PIPE_MARK={mark}".encode()
    for _ in range(200):
        found = []
        for pid, (_, started) in supervise.processes().items():
            try:
                with open(f"/proc/{pid}/environ", "rb") as f:
                    if any(x.startswith(needle) for x in f.read().split(b"\0")):
                        found.append((pid, started))
            except OSError:
                continue
        if not found:
            break
        count = max(count, len(found))
        for pid, started in found:
            supervise.end(pid, started)
        time.sleep(0.02)
    return count


# ---------------------------------------------------------------- what an end means

def judge(ended, report, limits, bad_report="", bad_outputs=""):
    """(verdict, message) of one try."""
    said = report.get("verdict")
    message = report.get("message", "")
    if ended.why == "stopped":
        return "STOPPED", "stopped"
    if ended.why == "machinery":
        return "INFRA", ended.note
    if ended.why == "memory":
        return "INFRA", f"used more than its ram_gb = {limits.ram_gb:g}"
    if ended.why == "disk":
        return "INFRA", "the disk ran full while it ran"
    if ended.undeclared:
        return "BROKEN", "it reads what its src does not name: " + ", ".join(ended.undeclared[:5])
    if ended.why == "limit":
        return "FAIL", f"ran longer than its limit_s = {limits.limit_s:g} and was ended"
    if ended.why == "signal":
        return "FAIL", f"crashed: signal {ended.signal} ({signal.strsignal(ended.signal)})"
    if bad_report or bad_outputs:
        return "BROKEN", bad_report or bad_outputs
    if ended.exit == 0:
        return (said if said else "PASS"), message
    if said in ("UNSURE", "INFRA", "BROKEN"):
        return said, message or f"exit {ended.exit}"
    return "FAIL", message or f"exit {ended.exit}"


def decide(kind, tries):
    """What follows from the tries so far, each {verdict, view, message}. Returns ("end", verdict, message) or
    ("again", view, message). One retry rule, README.md: INFRA again at most twice; a red step once more, alone and with the
    whole repository in view, so that a red test, a flaky one and a forgotten input can be told apart."""
    last = tries[-1]
    v, message = last["verdict"], last["message"]
    if v in ("BROKEN", "STOPPED", "UNSURE"):
        return "end", v, message
    if v == "INFRA":
        if sum(t["verdict"] == "INFRA" for t in tries) < INFRA_TRIES and kind != "effect":
            return "again", last["view"], message
        return "end", v, message
    answers = [t for t in tries if t["verdict"] in ("PASS", "FAIL")]
    red = [t for t in answers if t["verdict"] == "FAIL"]
    if v == "PASS":
        if not red:
            return "end", "PASS", message
        if last["view"] == "whole":
            return "again", "declared", "green with the whole repository in view: once more with its declared files"
        return "end", "UNSURE", f"red, then green with the same inputs. First: {red[0]['message']}"
    if kind in ("effect", "fetch"):
        return "end", "FAIL", message
    if len(answers) == 1:
        return "again", "whole", message
    if any(t["verdict"] == "PASS" for t in answers):
        return "end", "BROKEN", "an input is missing in src: green with the whole repository in view, red with its declared files"
    return "end", "FAIL", message


# ---------------------------------------------------------------- the engine

class Task:
    """One step on its way through a run."""

    def __init__(self, step):
        self.step = step
        self.state = "waiting"   # waiting | running | again | done | skipped
        self.key = self.material = None
        self.tries = []
        self.next = ("declared", 1.0)   # view and memory factor of the next try
        self.result = None
        self.lock = None
        self.way = 0.0           # seconds from its start to the end of everything that waits for it
        self.grant = (0, 0.0)
        self.looked = 0.0
        # only with a door (far.py)
        self.away = None         # where it is while it runs, if not here
        self.sought = False      # the shared store was asked for it
        self.waits = None        # since when it waits for the machine that runs effects
        self.held = False        # another machine will take it, only not yet
        self.lost = 0            # how often it went away and nothing came back
        self.note = ""           # why it cannot run elsewhere


class Engine:
    def __init__(self, run, tree, folders, store, machine, *, cores, ram_gb, fresh=False, anew=(), keep_going=False, say=print, estimate=None,
                 far=None, given=None):
        self.run, self.tree, self.folders, self.store, self.machine = run, tree, folders, store, machine
        self.cores, self.ram_gb = cores, ram_gb
        self.fresh, self.anew, self.keep_going, self.say = fresh, set(anew), keep_going, say
        self.far = far           # other machines and their store (far.Far), or None
        self.packs = None        # what other machines have in their object caches (packs.Packs), or None
        self.given = given       # {step: result} that stand for effects, which are not run (--cold), or None
        self.estimate = estimate or (lambda name: None)
        self.stop = threading.Event()   # somebody stopped the run
        self.cut = threading.Event()    # ends the steps that run: stop, or a red gate
        self.ended = queue.Queue()
        self.tasks = {}
        self.halt = None         # (verdict, text): why no new step is started
        self.alone = None        # the step that runs with nothing beside it
        self.whole = threading.Lock()
        self.copies = threading.Lock()
        self.began = time.monotonic()

    def halt_now(self):
        """From a signal: ends what runs. The same command later goes on with this run."""
        self.stop.set()
        self.cut.set()

    def image(self, step):
        return keys.image_of(step, self.machine.name)

    def reuses(self, t):
        """May its result come from a store?"""
        return t.step.reused and not self.fresh and t.step.name not in self.anew

    # ------------------------------------------------------------ the loop

    def go(self, steps, afterwards=None):
        """Runs these steps (dependencies first). Returns the run's verdict. afterwards() may name steps that are wrong all the same."""
        self.tasks = {s.name: Task(s) for s in steps}
        for t in reversed(list(self.tasks.values())):
            t.way += self.estimate(t.step.name) or t.step.est_s
            for d in t.step.deps:
                self.tasks[d].way = max(self.tasks[d].way, t.way)
        sweep(self.run.mark)  # if this run's engine was killed, its steps are being ended just now
        for d in ("work", "src", "whole"):
            make_away(f"{self.run.path}/{d}")
        self.tree.export(f"{self.run.path}/src", sorted({p for s in steps for p in s.src}))
        for name, r in (self.given or {}).items():
            if name in self.tasks:
                self.tasks[name].state, self.tasks[name].result, self.tasks[name].key = "done", r, r["key"]
                self.run.keep(r)
                self.run.journal.write("end", step=name, key=r["key"], verdict=r["verdict"], wall_s=0.0, message="as it was in the release")
        if self.far:
            self.far.join(self)
        self._resume()
        while True:
            self._start_ready()
            if not any(t.state == "running" for t in self.tasks.values()):
                if self.stop.is_set() or not self._waits_for_others():
                    break
            try:
                self._take_in(*self.ended.get(timeout=0.5))
            except queue.Empty:
                self._accepted()
        return self._close(afterwards)

    def _resume(self):
        """What ended in this run before the engine was killed or stopped stays ended."""
        before = {e["step"]: e for e in formats.Journal.read(self.run.journal_path) if e["ev"] == "end"}
        for t in self.tasks.values():
            e = before.get(t.step.name)
            if not e or t.state == "done" or e["verdict"] in ("INFRA", "STOPPED") or not self._make_key(t) or t.key != e["key"]:
                continue
            r = self.run.result(t.step.name)
            if r and r["key"] == t.key and r["verdict"] == e["verdict"] and all(self.store.get(o["sha256"]) for o in r["outputs"]):
                t.state, t.result = "done", r
                self._gate(t)
                if self.far:
                    self.far.passed(t)
        done = sum(t.state == "done" for t in self.tasks.values())
        if done:
            self.say(f"goes on with run {self.run.name}: {done} of {len(self.tasks)} steps had ended")

    def _passed(self, t):
        return t.state == "done" and (t.result["verdict"] == "PASS" or self.run.accepted(t.step.name, t.key))

    def _make_key(self, t):
        """The key needs the dependencies' outputs; False while one of them is missing."""
        if t.key is None:
            deps = [self.tasks[d] for d in t.step.deps]
            if not all(self._passed(d) for d in deps):
                return False
            t.material = keys.material(t.step, self.tree, self.folders, {d.step.name: d.result["digest"] for d in deps},
                                       image=self.image(t.step))
            t.key = self.store.put_bytes(t.material)
        return True

    def _start_ready(self):
        """Longest remaining way first. What does not fit now lets smaller ones pass."""
        while not self.stop.is_set() and not self.halt:
            ready = []
            for t in self.tasks.values():
                if t.state != "waiting" or (t.lock is None and time.monotonic() - t.looked < 0.4 and t.looked):
                    continue
                bad = [d for d in t.step.deps if self.tasks[d].state == "skipped" or
                       (self.tasks[d].state == "done" and not self._passed(self.tasks[d]))]
                if bad:
                    if any(self.tasks[d].state == "done" and self.tasks[d].result["verdict"] == "UNSURE" for d in bad):
                        continue  # a person may still accept it
                    t.state = "skipped"
                    self.run.journal.write("skip", step=t.step.name, because=bad)
                elif self._make_key(t):
                    ready.append(t)
            ready.sort(key=lambda t: -t.way)
            again = [t for t in self.tasks.values() if t.state == "again"]
            alone = [t for t in again if not t.step.gate]
            ready = [t for t in again if t.step.gate] + ready
            if self.alone:
                return
            if not any([self._start(t) for t in ready]):
                if alone and not self._here():
                    self._start(alone[0], alone=True)
                return

    def _here(self):
        """The steps that run on this machine."""
        return [x for x in self.tasks.values() if x.state == "running" and x.away is None]

    def mine(self, t):
        """Takes the lock on a result that others may make too. False while another engine of this machine makes it: look again
        soon. When it was made in the meantime, it is taken."""
        if not self.reuses(t) or t.lock is not None:
            return True
        t.lock = self.store.try_lock(t.step.name, t.key)
        t.looked = time.monotonic()
        if t.lock is None:
            return False
        self._take(t)
        return True

    def _start(self, t, alone=False):
        """Starts a step if it fits. True if something about it changed."""
        s = t.step
        if t.state == "waiting" and not t.tries:
            if self.given is not None and s.kind == "effect":
                t.state = "skipped"
                self.run.journal.write("skip", step=s.name, because=["a cold run has no effects"])
                return True
            if s.problem:
                self._finish(t, "BROKEN", s.problem)
                return True
            if self.reuses(t) and (self._take(t) or (self.far and self.far.seek(t))):
                return True
        lacks = [n for n in s.needs if not self.machine.offers(n)]
        if lacks:
            other = self.far.elsewhere(t, lacks) if self.far else None
            text = f"this machine does not offer {', '.join(lacks)}"
            t.held = other is False
            if other is None and t.tries:  # it ran elsewhere
                last = t.tries.pop()
                self._finish(t, last["verdict"], f"{last['message']} (not run a second time: {text})", last)
            elif other is None:
                self._finish(t, "INFRA", f"{text}: start it on one that does, or add --has{t.note}")
            return other is not False
        running = self._here()
        view, more = t.next
        want = min(s.cores, self.cores)
        cores = min(want, int(self.cores * OVERSELL) - sum(x.grant[0] for x in running))
        ram = s.ram_gb * more
        if cores < (want + 1) // 2:
            return bool(self.far) and self.far.give(t)
        room = self.ram_gb - sum(x.grant[1] for x in running)
        if ram > room or (running and ram > self.machine.free_gb()):
            if running:
                return bool(self.far) and self.far.give(t)
            other = self.far.elsewhere(t) if self.far else None
            t.held = other is False
            if other is None:
                self._finish(t, "INFRA", f"needs {ram:g} GB of memory, this machine has {self.ram_gb:g} for the engine: start it on a bigger one")
            return other is not False
        low = self.run.disk_low()
        if low and not running:
            self.store.trim()
            low = self.run.disk_low()
            if low:
                self._halt("INFRA", low)
                return True
        if low:
            return False
        if not self.mine(t):
            return False
        if t.state == "done":
            return True
        t.state, t.away, t.grant = "running", None, (cores, ram)
        self.alone = t if alone else None
        self.started(t, view, cores, ram)
        threading.Thread(target=self._work, args=(t, view, cores, ram), daemon=True, name=s.name).start()
        return True

    def started(self, t, view, cores, ram):
        self.run.journal.write("start", step=t.step.name, key=t.key, **{"try": len(t.tries) + 1}, cores=cores, ram_gb=round(ram, 3), view=view)

    def _waits_for_others(self):
        return any(t.state == "waiting" and t.key and (t.step.reused or t.held) and not self.halt for t in self.tasks.values())

    def _take(self, t):
        r = self.store.result(t.step.name, t.key)
        if not r or not self.store.usable(r):
            return False
        origin = r["reused_from"] or {"commit": r["commit"], "began": r["began"], "machine": r["machine"]}
        r = {**r, "reused_from": origin, "commit": self.tree.commit, "tree": self.tree.tree, "dirty": self.tree.dirty, "tries": []}
        self.run.keep(r)
        t.state, t.result = "done", r
        self._unlock(t)
        self.run.journal.write("take", step=t.step.name, key=t.key, **{"from": origin})
        self.run.journal.write("end", step=t.step.name, key=t.key, verdict="PASS", wall_s=0.0, message="from the store")
        self.say(f"PASS    {t.step.name}  from the store ({origin['machine']}, {origin['began']})")
        if self.far:
            self.far.passed(t)
        return True

    def _unlock(self, t):
        if t.lock is not None:
            os.close(t.lock)
            t.lock = None

    # ------------------------------------------------------------ one try, in its own thread

    def _work(self, t, view, cores, ram):
        self.ended.put((t, self.tried(t, view, cores, ram)))

    def tried(self, t, view, cores, ram):
        """One try, whatever happens in it."""
        try:
            return self._try(t, view, cores, ram)
        except OSError as e:
            if e.errno in (errno.ENOSPC, errno.EDQUOT):
                return self._no_try(t, view, ram, str(stores.disk_full(e, self.run.path)))
            return self._no_try(t, view, ram, f"{type(e).__name__}: {e}")
        except PipeError as e:
            return self._no_try(t, view, ram, str(e), e.verdict)
        except BaseException:  # a fault of the engine must never look like a red test, or hang the run
            return self._no_try(t, view, ram, "pipe itself failed: " + traceback.format_exc(limit=-3).strip())

    @staticmethod
    def _no_try(t, view, ram, message, verdict="INFRA"):
        return {"verdict": verdict, "exit": None, "began": formats.now(), "wall_s": 0.0, "cpu_s": 0.0, "peak_mb": 0, "ram_gb": ram,
                "view": view, "message": message, "log": None, "outputs": [], "report": {}, "why": "machinery"}

    def _try(self, t, view, cores, ram):
        s, n = t.step, len(t.tries) + 1
        work = f"{self.run.path}/work/{s.name.replace('/', '~')}.{n}"
        make_away(work)
        for d in ("view/dep", "view/in", "out", "tmp", "home"):
            os.makedirs(f"{work}/{d}")
        try:
            v, watched = self._lay_view(t, view, f"{work}/view")
            limits = Limits(cores=cores, ram_gb=ram, limit_s=s.limit_s, env=self._env(s, cores, ram), log=f"{work}/log.txt",
                            caches={c: self.store.cache(c, self.image(s)) for c in s.cache}, tmp=f"{work}/tmp",
                            home=f"{work}/home", report=f"{work}/report.json", stop=self.cut, net=s.net)
            with open(limits.log, "wb"):
                pass
            for c, folder in limits.caches.items() if self.packs else ():
                self.packs.fill(c, self.image(s), folder)
            began = formats.now()
            e = run_step(s, v, f"{work}/out", limits)
            if s.verify and e.why == "exit" and e.exit == 0:
                e2 = run_step(dataclasses.replace(s, run=s.verify), v, f"{work}/out", dataclasses.replace(limits, tmp=_fresh(limits.tmp)))
                e2.wall_s, e2.cpu_s = e.wall_s + e2.wall_s, e.cpu_s + e2.cpu_s
                e2.note = "verify: the outside world is not what the step says it made"
                e = e2
            spoiled = [p for p, was in watched.items() if _look(p) != was]
            if spoiled:
                self._halt("BROKEN", f"{s.name} wrote into files that other steps read")
                raise PipeError(f"it wrote into its inputs ({os.path.relpath(spoiled[0], work)}): inputs are read only. The run ends here, since "
                                f"other steps may have read them; mend the step and start again")
            bad_report, bad_outputs, outputs, report = "", "", [], {}
            try:
                report = formats.read_report(limits.report)
            except PipeError as err:
                bad_report = str(err)
            try:
                outputs = self._collect(s, f"{work}/out", e)
            except PipeError as err:
                bad_outputs = str(err)
            if e.left:
                with open(limits.log, "ab") as f:
                    f.write(f"\npipe: {e.left} processes were still there when the step had ended, and were ended\n".encode())
            verdict, message = judge(e, report, limits, bad_report, bad_outputs)
            for c, folder in limits.caches.items() if self.packs and verdict == "PASS" else ():
                self.packs.keep(c, self.image(s), folder)
            if e.note.startswith("verify") and verdict == "FAIL":
                message = f"{e.note} ({message})"
            log, _ = self.store.put_file(limits.log)
            seen = self._seen(s) if view == "whole" and verdict == "PASS" else ()
            return {"verdict": verdict, "exit": e.exit, "began": began, "wall_s": e.wall_s, "cpu_s": e.cpu_s, "peak_mb": e.peak_mb,
                    "ram_gb": round(ram, 2), "view": view, "message": message, "log": f"sha256:{log}", "outputs": outputs,
                    "report": report, "why": e.why, "seen": seen}
        finally:
            make_away(work)

    def _env(self, s, cores, ram):
        env = {"PATH": os.environ.get("PATH", "/usr/bin:/bin"), "LANG": "C.UTF-8", "TZ": "UTC", "PIPE_STEP": s.name, "PIPE_CORES": str(cores),
               "PIPE_MARK": f"{self.run.mark}-{os.urandom(6).hex()}",
               "PIPE_RAM_GB": f"{ram:g}", "CMAKE_BUILD_PARALLEL_LEVEL": str(cores), "CARGO_BUILD_JOBS": str(cores)}
        env.update({n: os.environ[n] for n in s.env if n in os.environ})
        if s.stamp:
            env.update(PIPE_VERSION=self.tree.version(), PIPE_COMMIT=self.tree.commit, PIPE_DATE=str(self.tree.commit_time()))
        return env

    def _lay_view(self, t, view, to):
        """The step's read-only folders. Returns the View and {file: how it looked} to see afterwards if the step wrote into one."""
        s, watched = t.step, {}
        src = f"{to}/src"
        if view == "whole":
            src = self._whole()
        else:
            for p in s.src:
                if self.tree.files[p][0] != "160000":
                    link(f"{self.run.path}/src/{p}", f"{src}/{p}")
        for name, paths in s.inputs:
            folder = self.folders[name]
            changed = folder.changed(paths)
            if changed:
                raise infra(f"{folder.path}/{changed[0]} is not what it was when the run began: let nothing write into the folder, then "
                            f"start the same command again")
            for p in (folder.files if view == "whole" else paths):
                self._link_input(folder, p, f"{to}/in/{name}/{p}")
            if view != "whole":
                watched.update({f"{to}/in/{name}/{p}": None for p in paths})
        for d in s.deps:
            os.makedirs(f"{to}/dep/{d}", exist_ok=True)
            if not self.store.lay_out(self.tasks[d].result, f"{to}/dep/{d}"):
                raise infra(f"an output of {d} is gone from the store or damaged: start the same command again and it is made anew")
            watched.update({f"{to}/dep/{d}/{o['path']}": None for o in self.tasks[d].result["outputs"]})
        if view != "whole":
            watched.update({f"{src}/{p}": None for p in s.src if self.tree.files[p][0] != "160000"})
        read_only(to)
        return View(src, f"{to}/dep", f"{to}/in"), {p: _look(p) for p in watched}

    def _link_input(self, folder, path, to):
        """A link to the given folder's file. Where the disk or the owner does not allow that, one copy per run, linked from then on."""
        source = f"{folder.path}/{path}"
        if folder.files[path][0] == "link":
            os.makedirs(os.path.dirname(to), exist_ok=True)
            os.symlink(os.readlink(source), to)
            return
        os.makedirs(os.path.dirname(to), exist_ok=True)
        try:
            os.link(source, to)
        except OSError as e:
            if e.errno not in (errno.EXDEV, errno.EPERM, errno.EMLINK, errno.EOPNOTSUPP):
                raise
            copy = f"{self.run.path}/in/{folder.name}/{path}"
            with self.copies:
                if not os.path.exists(copy):
                    os.makedirs(os.path.dirname(copy), exist_ok=True)
                    shutil.copy2(source, f"{copy}.tmp")
                    os.replace(f"{copy}.tmp", copy)
            os.link(copy, to)

    def _whole(self):
        """The whole repository, for the second run of a red step. Every file's read time is set back, so that afterwards the ones
        the step opened can be told."""
        path = f"{self.run.path}/whole"
        with self.whole:
            if not os.path.exists(f"{path}.ok"):
                make_away(path)
                self.tree.export(path, sorted(self.tree.files))
                read_only(path)
                with open(f"{path}.ok", "w", encoding="ascii"):
                    pass
            for p, (mode, _) in self.tree.files.items():
                if mode not in ("160000", "120000"):
                    s = os.stat(f"{path}/{p}")
                    os.utime(f"{path}/{p}", ns=(0, s.st_mtime_ns))
        return path

    def _seen(self, s):
        """Files of the whole view that were read and that the step does not declare. () where the disk does not note reads."""
        declared, out = set(s.src), []
        for p, (mode, _) in self.tree.files.items():
            if p not in declared and mode not in ("160000", "120000") and os.stat(f"{self.run.path}/whole/{p}").st_atime_ns:
                out.append(p)
        return tuple(sorted(out))

    def _collect(self, s, out, ended):
        """The step's outputs into the store. A step that passed must have made exactly what it declares."""
        made = []
        for base, dirs, files in os.walk(out):
            os.chmod(base, 0o755)
            made += [os.path.relpath(os.path.join(base, n), out) for n in [*files, *(d for d in dirs if os.path.islink(os.path.join(base, d)))]]
        good = ended.why == "exit" and ended.exit == 0
        rules = {p: graphs.pattern(p) for p in s.out}
        extra = [p for p in made if not any(r.fullmatch(p) for r in rules.values())]
        if not good:  # what a red step leaves is kept as far as it is declared
            made = [p for p in made if p not in extra]
        elif extra:
            raise PipeError(f"it left an output that its out does not name: {extra[0]}" + (f" (and {len(extra) - 1} more)" if extra[1:] else ""))
        missing = [p for p, r in rules.items() if not any(r.fullmatch(x) for x in made)]
        if missing and good:
            raise PipeError(f"it ended well but made no file for its out {missing[0]!r}")
        outputs = []
        for p in sorted(made):
            full = os.path.join(out, p)
            mode = os.lstat(full).st_mode
            if stat.S_ISLNK(mode):
                target = os.fsencode(os.readlink(full))
                outputs.append({"path": p, "mode": "link", "sha256": self.store.put_bytes(target), "size": len(target)})
            elif stat.S_ISREG(mode):
                os.chmod(full, 0o644)
                sha, size = self.store.put_file(full)
                outputs.append({"path": p, "mode": "755" if mode & 0o111 else "644", "sha256": sha, "size": size})
            else:
                raise PipeError(f"its output {p} is neither a file nor a link")
        if s.kind == "fetch" and good and [o["sha256"] for o in outputs] != [s.sha256]:
            raise PipeError(f"it brought {', '.join(o['sha256'] for o in outputs) or 'nothing'}, not the one file with the SHA-256 it names ({s.sha256})")
        return outputs

    # ------------------------------------------------------------ after a try

    def _take_in(self, t, tried):
        """tried is None when it was away and nothing came of it: it is looked at again as if it had never gone."""
        if tried is None:
            t.state, t.away, t.grant = "waiting", None, (0, 0.0)
            return
        t.tries.append(tried)
        self.alone = None
        if self.cut.is_set() and not self.stop.is_set() and tried["verdict"] == "STOPPED":
            t.state = "skipped"
            self._unlock(t)
            self.run.journal.write("skip", step=t.step.name, because=[self.halt[1]])
            return
        what, *more = decide(t.step.kind, t.tries)
        if self.stop.is_set() and tried["verdict"] != "PASS":
            what, more = "end", ["STOPPED", "stopped"]
        if what == "again":
            view, message = more
            if tried["why"] == "memory":
                t.next = (view, t.next[1] * MORE_MEMORY)
                message += f"; again with {t.step.ram_gb * t.next[1]:g} GB"
            else:
                t.next = (view, t.next[1])
            t.state = "again" if "whole" in (view, tried["view"]) else "waiting"
            self.run.journal.write("again", step=t.step.name, verdict=tried["verdict"], message=message)
            self.say(f"{tried['verdict']:<7} {t.step.name}  {message}  (runs once more)")
            return
        verdict, message = more
        if verdict == "BROKEN" and len(t.tries) > 1:
            seen = next((x["seen"] for x in t.tries if x.get("seen")), ())
            message += f". It reads: {', '.join(seen[:6])}" + (f" and {len(seen) - 6} more" if seen[6:] else "") if seen else \
                ". Its name is not known here: this disk does not note reads"
        self._finish(t, verdict, message, tried)

    def _finish(self, t, verdict, message, tried=None):
        s = t.step
        tried = tried or self._no_try(t, "declared", s.ram_gb, message, verdict)
        report = tried["report"]
        findings = report.get("findings", [])
        if message and verdict != "PASS" and not any(f["message"] == message for f in findings):
            findings = [{"message": message}, *findings]
        fields = {k: report[k] for k in formats.LAB_FIELDS if k in report}
        r = formats.new_result(
            step=s.name, key=t.key or "0" * 64, verdict=verdict, exit=tried["exit"], commit=self.tree.commit, tree=self.tree.tree,
            dirty=self.tree.dirty, machine=tried.get("machine", self.machine.name), image=self.image(s), seal=SEAL, began=tried["began"],
            wall_s=tried["wall_s"], cpu_s=tried["cpu_s"], peak_mb=tried["peak_mb"], outputs=tried["outputs"], tests=report.get("tests"),
            findings=findings, log=tried["log"], again=self.run.again(s.name),
            tries=[{k: x[k] for k in ("verdict", "exit", "began", "wall_s", "peak_mb", "ram_gb", "view", "message", "log")}
                   for x in t.tries if x is not tried],
            **{"class": tried.get("class", self.machine.cls)}, **fields)
        if verdict != "STOPPED" and t.key:
            self.store.put_result(r)
        self.run.keep(r)
        t.state, t.result = "done", r
        self._unlock(t)
        self.run.journal.write("end", step=s.name, key=r["key"], verdict=verdict, wall_s=r["wall_s"], message=message)
        self.say(f"{verdict:<7} {s.name}  {r['wall_s']:.1f} s" + (f"  {message}" if message and verdict != "PASS" else "") +
                 (f"  (on {tried['machine']})" if "machine" in tried else ""))
        self._gate(t)
        if self.far:
            self.far.passed(t)

    def _gate(self, t):
        if t.step.gate and not self._passed(t) and not self.keep_going and not self.halt:
            self._halt(t.result["verdict"], f"the gate {t.step.name} is {t.result['verdict']} (--keep-going goes on)")
            self.cut.set()

    def _halt(self, verdict, text):
        self.halt = (verdict, text)
        self.say(f"no new step is started: {text}")

    def _accepted(self):
        self.run.read_accepts()

    def _close(self, afterwards=None):
        forgotten = False
        for t in self.tasks.values():
            if t.state in ("waiting", "again") and not self.stop.is_set():
                if t.tries:  # its second try could not be started any more
                    self._finish(t, t.tries[-1]["verdict"], t.tries[-1]["message"] + " (not run a second time)", t.tries.pop())
                    continue
                bad = [d for d in t.step.deps if not self._passed(self.tasks[d])]
                self.run.journal.write("skip", step=t.step.name, because=bad or [self.halt[1] if self.halt else "not started"])
                forgotten |= not bad and not self.halt
        verdicts = ["PASS" if self._passed(t) else t.result["verdict"] for t in self.tasks.values() if t.state == "done"]
        if self.stop.is_set():
            verdicts.append("STOPPED")
        elif self.halt:
            verdicts.append(self.halt[0])
        elif forgotten:  # a fault of the engine: a run that left out a step without a reason is never green
            verdicts.append("INFRA")
        if afterwards and not self.stop.is_set() and afterwards():
            verdicts.append("FAIL")
        verdict = formats.worst(verdicts)
        self.run.journal.write("done", verdict=verdict, exit=formats.EXIT[verdict], wall_s=round(time.monotonic() - self.began, 1))
        for d in ("src", "whole", "work", "in"):
            make_away(f"{self.run.path}/{d}")
        if os.path.exists(f"{self.run.path}/whole.ok"):
            os.unlink(f"{self.run.path}/whole.ok")
        self.store.trim()
        return verdict


def link(src, to):
    os.makedirs(os.path.dirname(to), exist_ok=True)
    os.link(src, to, follow_symlinks=False)


def read_only(folder):
    """No step makes or removes a file here. Folders only: the files in them are read only already, or not ours to change."""
    for base, _, _ in os.walk(folder):
        os.chmod(base, 0o555)


def _look(path):
    try:
        s = os.lstat(path)
        return s.st_size, s.st_mtime_ns, s.st_mode
    except FileNotFoundError:
        return None


def _fresh(folder):
    make_away(folder)
    os.makedirs(folder)
    return folder


def make_away(path):
    """Removes a folder that has read-only folders in it."""
    if not os.path.lexists(path):
        return
    for base, _, _ in os.walk(path):
        os.chmod(base, 0o755)
    shutil.rmtree(path, ignore_errors=True)
    if os.path.lexists(path):
        raise infra(f"cannot remove {path}: does something still write there?")

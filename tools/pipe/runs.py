# SPDX-License-Identifier: MIT
"""This machine, and the folder of one run: which run a command goes on with, its journal, its results, who accepted what."""
import fcntl
import getpass
import hashlib
import json
import os
import re
import shutil
import socket
import subprocess
import time

import formats
from formats import PLAN_SCHEMA, PipeError, canonical, write_atomic
from store import free_bytes

GB = 1 << 30
KEEP_RUNS, KEEP_DAYS = 20, 14
RESERVED = ("pc", "game-server", "windows", "mac")   # never guessed from a program on PATH


class Machine:
    def __init__(self, cores=None, ram_gb=None, has=()):
        env = os.environ
        self.name = env.get("PIPE_MACHINE") or socket.gethostname()
        have, free = len(os.sched_getaffinity(0)), self.free_gb()
        # a pipe that is itself a step of another one takes that step's share
        self.cores = cores or int(env.get("PIPE_CORES") or have)
        self.ram_gb = ram_gb or float(env.get("PIPE_RAM_GB") or max(1, int(free * 0.9)))
        self.cls = env.get("PIPE_CLASS") or f"{have}c{round(self._mem('MemTotal') / GB)}g"
        self.has = set(has)

    @staticmethod
    def _mem(field):
        with open("/proc/meminfo", encoding="ascii") as f:
            for line in f:
                if line.startswith(field + ":"):
                    return int(line.split()[1]) * 1024
        return 0

    def free_gb(self):
        free = self._mem("MemAvailable")
        try:  # in a container with a limit of its own
            with open("/sys/fs/cgroup/memory.max", encoding="ascii") as f, open("/sys/fs/cgroup/memory.current", encoding="ascii") as g:
                free = min(free, int(f.read()) - int(g.read()))
        except (OSError, ValueError):
            pass
        return free / GB

    def offers(self, tag):
        return tag in self.has or (tag not in RESERVED and shutil.which(tag) is not None)


class Run:
    """~/kiln-runs/<name>/: plan.json, journal.jsonl, accept.jsonl, steps/<step>/{result.json,log.txt}"""

    def __init__(self, path):
        self.path = path
        self.name = os.path.basename(path)
        self.journal_path = f"{path}/journal.jsonl"
        self.journal = None
        self.lock = None
        self.mark = hashlib.sha256(os.path.realpath(path).encode()).hexdigest()[:16]
        self._accepted = {}
        self.read_accepts()

    # ------------------------------------------------------------ what is in it

    def plan(self):
        try:
            with open(f"{self.path}/plan.json", encoding="utf-8") as f:
                p = json.load(f)
        except (OSError, ValueError) as e:
            raise PipeError(f"{self.path}/plan.json cannot be read ({e}): the run was never begun") from None
        if p.get("schema") != PLAN_SCHEMA:
            raise PipeError(f"{self.path}/plan.json has format {p.get('schema')!r}, this pipe knows {PLAN_SCHEMA}: use the pipe that wrote it")
        return p

    def events(self):
        return formats.Journal.read(self.journal_path)

    def folder(self, step):
        return f"{self.path}/steps/{step.replace('/', '~')}"

    def result(self, step):
        try:
            with open(f"{self.folder(step)}/result.json", "rb") as f:
                return formats.check_result(json.loads(f.read()))
        except (FileNotFoundError, ValueError, PipeError):
            return None

    def keep(self, r):
        folder = self.folder(r["step"])
        os.makedirs(folder, exist_ok=True)
        write_atomic(f"{folder}/result.json", json.dumps(r, ensure_ascii=False, indent=1).encode() + b"\n")

    def read_accepts(self):
        try:
            with open(f"{self.path}/accept.jsonl", "rb") as f:
                lines = f.read().splitlines()
        except FileNotFoundError:
            return
        for line in lines:
            try:
                a = json.loads(line)
                self._accepted[a["step"], a["key"]] = a
            except (ValueError, KeyError):
                continue

    def accepted(self, step, key):
        return self._accepted.get((step, key))

    def accept(self, step, reason, by=""):
        r = self.result(step)
        if r is None:
            raise PipeError(f"{step} has no result in run {self.name}: pipe status shows its steps")
        if r["verdict"] != "UNSURE":
            raise PipeError(f"{step} is {r['verdict']}, and only UNSURE can be accepted: " +
                            {"PASS": "there is nothing to accept", "FAIL": "mend what it found, or the check"}.get(r["verdict"], "mend that first"))
        return self.learn({"schema": PLAN_SCHEMA, "t": formats.now(), "step": step, "key": r["key"], "reason": reason, "by": by or _person()})

    def learn(self, a):
        """Notes what a person accepted, here or on the machine they sit at."""
        step, reason, by = a["step"], a["reason"], a["by"]
        self.read_accepts()
        if (step, a["key"]) in self._accepted:
            return a
        with open(f"{self.path}/accept.jsonl", "ab") as f:
            f.write(canonical(a) + b"\n")
            f.flush()
            os.fsync(f.fileno())
        j = formats.Journal(self.journal_path)
        j.write("accept", step=step, key=a["key"], reason=reason, by=by)
        j.close()
        self.read_accepts()
        return a

    def again(self, step):
        inputs = "".join(f" --input {k}={v}" for k, v in sorted(self.plan()["inputs"].items()))
        return f"pipe run {step}{inputs}"

    def disk_low(self):
        s = os.statvfs(self.path)
        least = min(0.05 * s.f_blocks * s.f_frsize, 20e9)
        have = free_bytes(self.path)
        return f"the disk of {self.path} has {have / 1e9:.1f} GB free, under the {least / 1e9:.1f} GB kept free. Make room" if have < least else ""

    # ------------------------------------------------------------ who works on it

    def take(self):
        """The lock that says an engine is at work here. False if another one is."""
        fd = os.open(f"{self.path}/lock", os.O_RDWR | os.O_CREAT, 0o644)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            os.close(fd)
            return False
        self.lock = fd
        return True

    def alive(self):
        """Is an engine at work here?"""
        try:
            fd = os.open(f"{self.path}/lock", os.O_RDONLY)
        except FileNotFoundError:
            return False
        try:
            fcntl.flock(fd, fcntl.LOCK_SH | fcntl.LOCK_NB)
            return False
        except BlockingIOError:
            return True
        finally:
            os.close(fd)

    def done(self):
        """The last `done` line if nothing began after it, else None."""
        last = next((e for e in reversed(self.events()) if e["ev"] in ("begin", "done")), None)
        return last if last and last["ev"] == "done" else None


class Runs:
    def __init__(self, root):
        self.root = os.path.abspath(os.path.expanduser(root))

    def all(self):
        """Newest first."""
        found = []
        for name in os.listdir(self.root) if os.path.isdir(self.root) else ():
            try:
                found.append((os.stat(f"{self.root}/{name}/plan.json").st_mtime_ns, name))
            except (FileNotFoundError, NotADirectoryError):
                continue  # never begun, tidied away just now, or not a run
        return [Run(f"{self.root}/{name}") for _, name in sorted(found, reverse=True)]

    def find(self, name=None):
        runs = self.all()
        if not runs:
            raise PipeError(f"no run in {self.root} yet: start one with pipe run TARGET")
        if name is None:
            return runs[0]
        hits = [r for r in runs if r.name == name] or [r for r in runs if r.name.startswith(name)]
        if len(hits) != 1:
            raise PipeError(f"{'no run is' if not hits else 'several runs are'} called {name!r}. The newest: {', '.join(r.name for r in runs[:5])}")
        return hits[0]

    def open(self, target, identity, plan):
        """(Run, state): "new", "resumed", or "busy" when another engine runs the same thing now. The same command goes on with its
        last run unless that one gave an answer."""
        os.makedirs(self.root, exist_ok=True)
        ident = hashlib.sha256(canonical(identity)).hexdigest()[:8]
        base = re.sub(r"[^A-Za-z0-9_.-]", "-", target)[:60] + f"-{ident}"
        guard = os.open(f"{self.root}/.lock", os.O_RDWR | os.O_CREAT, 0o644)
        try:
            fcntl.flock(guard, fcntl.LOCK_EX)
            last = next((r for r in self.all() if re.fullmatch(re.escape(base) + r"-\d+", r.name)), None)
            if last:
                if not last.take():
                    return last, "busy"
                done = last.done()
                if done is None or done["verdict"] in ("STOPPED", "INFRA") or (done["verdict"] == "UNSURE" and last._accepted):
                    write_atomic(f"{last.path}/plan.json", _json({**plan, "run": last.name}))
                    last.journal = formats.Journal(last.journal_path)
                    return last, "resumed"
                os.close(last.lock)
            n = 1 + max((int(r.name.rpartition("-")[2]) for r in self.all() if re.fullmatch(re.escape(base) + r"-\d+", r.name)), default=0)
            run = Run(f"{self.root}/{base}-{n}")
            os.makedirs(f"{run.path}/steps", exist_ok=True)  # it is there without a plan if an engine was killed right here
            run.take()
            write_atomic(f"{run.path}/plan.json", _json({**plan, "run": run.name}))
            run.journal = formats.Journal(run.journal_path)
            return run, "new"
        finally:
            os.close(guard)

    def tidy(self):
        """Old runs go: more than 14 days old and not among the newest 20. Their results stay in the store."""
        import execute
        for r in self.all()[KEEP_RUNS:]:
            if time.time() - os.stat(f"{r.path}/plan.json").st_mtime > KEEP_DAYS * 86400 and not r.alive():
                execute.make_away(r.path)


def _json(v):
    return json.dumps(v, ensure_ascii=False, indent=1).encode() + b"\n"


def _person():
    r = subprocess.run(["git", "config", "user.name"], capture_output=True, text=True)
    return r.stdout.strip() or getpass.getuser()


def folders_of(given):
    """["release=/some/folder"] -> {"release": "/some/folder"}"""
    out = {}
    for g in given:
        name, eq, path = g.partition("=")
        if not eq or not name or not path:
            raise PipeError(f"--input {g}: must be NAME=DIR")
        if name in out:
            raise PipeError(f"--input {name} is given twice")
        out[name] = path
    return out

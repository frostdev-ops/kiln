#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The files of a release while it is still being built (KILN_PIPE_STAGES with the word files; docs/kiln/launcher/releasing.md, "Files that
come early").

On the machine that builds; lib/early-files.sh calls these, EARLY is <work>/early:
  put EARLY STAGE COMMIT NAME=FILE...    copies what a stage finished to EARLY/release/NAME (NAME/, or none: under its own name), then lists it
  folder EARLY COMMIT OUT STAGE...       the finished folder: copies what no stage gave before, then lists all of it. STAGE...: all names, the
                                         last one is the folder's own; one that never came (a build without samples) gets an empty list
  also EARLY NAME COMMIT DIR SUFFIX      lists the files of a folder beside the release where they lie (the symbols, the API's XML files)
On the PC that started the build; lib/remote-early.sh calls it:
  pull CONFIG.json                       fetches what is listed until the folder is whole. Exit 0: it is; 3: it gave up, and says why

A list is EARLY/lists/STAGE.json as tools/pipe reads it (tools/pipe/stages.py), or EARLY/also/NAME.json, which has the files' times too. It is
written under another name and renamed when its files are there. On the PC a file has its name only when its hash is the listed one: until
then it lies in another folder, CONFIG's "arriving", where a transfer that was cut goes on."""
import concurrent.futures
import hashlib
import json
import os
import re
import shlex
import shutil
import subprocess
import sys
import tempfile
import time

SCHEMA = 1
GIVE_UP_S = 600     # so long without the machine, and the files come after the build, as they do without the word
GAME_S = 20         # tools/run's game watcher touches its file every 5 s while a game runs
TRIES = 3           # so often may one file arrive with another content than the listed one


class Trouble(Exception):
    """The files cannot come early. Never the end of a release: they are fetched and checked when the folder is finished."""


class Lost(Exception):
    """The connection: asked again."""


def sha_of(path):
    with open(path, "rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def write(path, data):
    """The whole file or none of it."""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    f, tmp = tempfile.mkstemp(dir=os.path.dirname(path), prefix=".new-")
    with os.fdopen(f, "wb") as out:
        out.write(data)
    os.chmod(tmp, 0o644)
    os.replace(tmp, path)


def write_list(path, d):
    write(path, json.dumps({"schema": SCHEMA, **d}, ensure_ascii=False).encode())


def files_of(root, suffix=""):
    """{path in root: its stat}"""
    out = {}
    for d, _, names in os.walk(root):
        for n in names:
            full = os.path.join(d, n)
            if os.path.islink(full):
                raise Trouble(f"{full} is a link")
            if n.endswith(suffix):
                out[os.path.relpath(full, root)] = os.stat(full)
    return out


def mode_of(st):
    return "755" if st.st_mode & 0o100 else "644"


# ---------------------------------------------------------------- on the machine that builds

def copy(source, early, name):
    """[mode, sha256] of the copy EARLY/release/NAME. A copy, not a link: a later stage may write into its own file again."""
    to = f"{early}/release/{name}"
    if os.path.lexists(to):
        raise Trouble(f"{name} is there from an earlier stage")
    h, tmp, st = hashlib.sha256(), f"{early}/tmp/{os.getpid()}", os.stat(source)
    with open(source, "rb") as f, open(tmp, "wb") as out:
        while b := f.read(1 << 20):
            h.update(b)
            out.write(b)
    os.chmod(tmp, int(mode_of(st), 8))
    os.utime(tmp, ns=(st.st_atime_ns, st.st_mtime_ns))
    os.makedirs(os.path.dirname(to), exist_ok=True)
    os.rename(tmp, to)
    return [mode_of(st), h.hexdigest()]


def put(early, stage, commit, words):
    rows = []
    for w in words:
        name, _, source = w.partition("=")
        name += os.path.basename(source) if name[-1:] in ("", "/") else ""
        rows.append([name, *copy(source, early, name)])
    write_list(f"{early}/lists/{stage}.json", {"stage": stage, "commit": commit, "inputs": {"release": rows}})


def folder(early, commit, out, stages):
    given = {}
    for s in stages[:-1]:
        try:
            with open(f"{early}/lists/{s}.json", "rb") as f:
                given.update({p: [mode, sha] for p, mode, sha in json.load(f)["inputs"]["release"]})
        except FileNotFoundError:
            write_list(f"{early}/lists/{s}.json", {"stage": s, "commit": commit, "inputs": {"release": []}})
    with open(f"{out}/SHA256SUMS", encoding="utf-8") as f:
        sums = {line[66:]: line[:64] for line in f.read().splitlines()}
    sums["SHA256SUMS"] = sha_of(f"{out}/SHA256SUMS")
    there, rows = files_of(out), []
    for p in sorted({*there, *sums, *given}):
        if p not in there or p not in sums:
            raise Trouble(f"{p}: " + ("not in SHA256SUMS" if p in there else "not in the finished folder"))
        row = [mode_of(there[p]), sums[p]]
        if (given[p] if p in given else copy(f"{out}/{p}", early, p)) != row:
            raise Trouble(f"{p} in the finished folder is another file than the one that was given out")
        rows.append([p, *row])
    write_list(f"{early}/also/release.json", {"name": "release", "commit": commit, "folder": out, "files": [[*r, there[r[0]].st_mtime_ns] for r in rows]})
    write_list(f"{early}/lists/{stages[-1]}.json", {"stage": stages[-1], "commit": commit, "inputs": {"release": rows}})


def also(early, name, commit, root, suffix):
    there = sorted(files_of(root, suffix).items())
    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        sums = list(pool.map(lambda x: sha_of(f"{root}/{x[0]}"), there))
    write_list(f"{early}/also/{name}.json", {"name": name, "commit": commit, "folder": os.path.realpath(root),
                                             "files": [[p, mode_of(st), sha, st.st_mtime_ns] for (p, st), sha in zip(there, sums)]})


# ---------------------------------------------------------------- on the PC

def checked(text, what, commit):
    """A list from the machine. It decides which files this PC writes, so nothing in it may lead out of the folder."""
    try:
        d = json.loads(text)
        rows = d["inputs"]["release"] if "inputs" in d else d["files"]
        ok = d["schema"] == SCHEMA and all(
            len(r) == (3 if "inputs" in d else 4) and isinstance(r[0], str) and r[0] and r[0].isprintable() and not r[0].startswith("/")
            and os.path.normpath(r[0]) == r[0] and r[0].split("/")[0] != ".." and r[1] in ("644", "755") and re.fullmatch("[0-9a-f]{64}", r[2])
            and all(isinstance(t, int) for t in r[3:]) for r in rows)
    except (ValueError, KeyError, TypeError, AttributeError):
        ok = False
    if not ok:
        raise Trouble(f"{what} from the machine is no list of files")
    if d["commit"] != commit:
        raise Trouble(f"{what} from the machine is of another commit than {commit}")
    return d, rows


class Pull:
    def __init__(self, c, say=print):
        self.c, self.say = c, say
        self.have = {}    # sha256 -> a file here with that content
        self.listed = {}  # path in the release folder -> [mode, sha256]
        self.taken = set()
        self.down = None  # since when the machine does not answer

    # ---- the connection

    def on(self, script):
        try:
            r = subprocess.run([*self.c["ssh"], self.c["host"], script], stdin=subprocess.DEVNULL, capture_output=True, timeout=120)
        except subprocess.TimeoutExpired:
            raise Lost("ssh: no answer in 120 s") from None
        if r.returncode:
            raise Lost(f"ssh: {r.stderr.decode(errors='replace').strip()[-300:] or f'exit {r.returncode}'}")
        return r.stdout.decode(errors="replace")

    def patient(self, what):
        """What, tried again while the connection is away. Trouble after GIVE_UP_S."""
        while True:
            try:
                out = what()
                self.down = None
                return out
            except Lost as e:
                now = time.monotonic()
                if self.down is None:
                    self.down = now
                    self.say(f"{e}: trying again")
                if now - self.down > self.c.get("give_up_s", GIVE_UP_S):
                    raise Trouble(f"the machine did not answer for {now - self.down:.0f} s: {e}") from None
                time.sleep(self.c.get("pause_s", 3))

    def playing(self):
        try:
            return time.time() - os.stat(self.c["game"]).st_mtime < GAME_S
        except OSError:
            return False

    def rsync(self, *args, names=None):
        """One transfer. It starts again with the other limit when a game begins or ends: what is there already stays."""
        while True:
            slow = self.playing()
            limit = [f"--bwlimit={self.c['game_kbps']}"] if slow else []
            with tempfile.TemporaryFile() as listed, tempfile.TemporaryFile() as said:
                listed.write("".join(n + "\0" for n in names or ()).encode())
                listed.seek(0)
                p = subprocess.Popen(["rsync", *limit, "--timeout=60", "-e", shlex.join(self.c["ssh"]), *args],
                                     stdin=listed if names else subprocess.DEVNULL, stdout=said, stderr=said)
                try:
                    while p.poll() is None and self.playing() == slow:
                        time.sleep(0.2)
                finally:
                    turned = p.poll() is None
                    if turned:
                        p.terminate()
                        p.wait()
                if turned:
                    self.say("a game runs: slower from here" if not slow else "no game any more: at full speed")
                    continue
                said.seek(0)
                text = said.read().decode(errors="replace").strip()[-300:]
            if p.returncode in (23, 24):
                raise Trouble(f"a listed file is not on the machine any more: {text}")
            if p.returncode:
                raise Lost(f"rsync: {text or f'exit {p.returncode}'}")
            return

    # ---- the files

    def look(self):
        """The lists that the machine has: names like lists/runtime and also/symbols."""
        said = self.on(f"cd {shlex.quote(self.c['early'])} 2>/dev/null || exit 0; [ ! -e failed ] || {{ echo 'failed:'; cat failed; exit 0; }}; "
                       "for f in lists/*.json also/*.json; do [ ! -e \"$f\" ] || echo \"$f\"; done")
        if said.startswith("failed:"):
            raise Trouble("the machine stopped giving files out early: " + "".join(x if x.isprintable() else " " for x in said[7:300]).strip())
        return [n[:-5] for n in said.split() if re.fullmatch(r"(lists|also)/[a-z0-9-]+\.json", n)]

    def list(self, name):
        text = self.patient(lambda: self.on(f"cat {shlex.quote(self.c['early'])}/{name}.json"))
        return checked(text, f"the list {name}", self.c["commit"])

    def fetch(self, source, to, rows):
        """Every file of the rows (path, mode, sha256[, time]) into the folder `to`, from the folder `source` there. Returns how many bytes came."""
        arriving, came = self.c["arriving"], 0
        os.makedirs(arriving, exist_ok=True)
        for attempt in range(TRIES + 1):
            missing = []
            for p, mode, sha, *when in rows:
                full = f"{to}/{p}"
                if self.have.get(sha) != full and not (os.path.isfile(full) and not os.path.islink(full) and sha_of(full) == sha):
                    if sha not in self.have or not self.twin(self.have[sha], full, sha):
                        missing.append(p)
                        continue
                self.have[sha] = full
                os.chmod(full, int(mode, 8))
                if when:
                    os.utime(full, ns=(when[0], when[0]))
            if not missing:
                return came
            if attempt == TRIES:
                raise Trouble(f"{missing[0]} arrived {TRIES} times, and never as its list says")
            self.patient(lambda: self.rsync("--times", "--partial", "--inplace", "-z", "--compress-choice=zstd", "--from0", "--files-from=-",
                                            f"{self.c['host']}:{source}/", f"{arriving}/", names=missing))  # noqa: B023
            wanted = {p: sha for p, _, sha, *_ in rows}
            for p in missing:
                got, full = f"{arriving}/{p}", f"{to}/{p}"
                came += os.path.getsize(got)
                if sha_of(got) != wanted[p]:
                    self.say(f"{p}: not what its list says; fetching it again")
                    os.unlink(got)
                    continue
                os.makedirs(os.path.dirname(full), exist_ok=True)
                os.replace(got, full)
                self.have[wanted[p]] = full

    def twin(self, source, full, sha):
        """The same content under another name: copied here."""
        tmp = f"{self.c['arriving']}/.twin"
        try:
            shutil.copyfile(source, tmp)
        except OSError:
            return False
        if sha_of(tmp) != sha:
            return False
        os.makedirs(os.path.dirname(full), exist_ok=True)
        os.replace(tmp, full)
        return True

    @staticmethod
    def only(root, keep):
        """Removes what is in the folder and not in `keep`: files of an earlier run."""
        for d, dirs, names in os.walk(root, topdown=False):
            for n in names:
                if os.path.relpath(os.path.join(d, n), root) not in keep:
                    os.unlink(os.path.join(d, n))
            for n in dirs:
                full = os.path.join(d, n)
                if os.path.islink(full):
                    os.unlink(full)
                elif not os.listdir(full):
                    os.rmdir(full)

    def stage(self, name):
        t0 = time.monotonic()
        d, rows = self.list(f"lists/{name}")
        if d.get("stage") != name:
            raise Trouble(f"the list of {name} is the one of {str(d.get('stage'))[:40]!r}")
        for p, mode, sha in rows:
            if self.listed.setdefault(p, [mode, sha]) != [mode, sha]:
                raise Trouble(f"{p}: {name} lists another file than an earlier stage")
        new = [r for r in rows if r[0] not in self.taken]
        came = self.fetch(f"{self.c['early']}/release", self.c["to"], new)
        self.taken.update(r[0] for r in new)
        inputs = {"release": rows}
        if name == self.c["stages"][-1]:
            inputs["relay"] = self.whole(rows)
        write_list(f"{self.c['lists']}/{name}.json", {"stage": name, "commit": d["commit"], "inputs": inputs})
        self.say(f"{name}: {len(new)} files, {came / 1e6:.1f} MB in {time.monotonic() - t0:.1f} s")

    def whole(self, rows):
        """The finished folder: nothing else is in it, and it has the times and rights of the one there, so the last look (fetch_folder)
        finds nothing to do. Returns the files that say what this PC signed, for the checks here."""
        d, timed = self.list("also/release")
        if [r[:3] for r in timed] != rows:
            raise Trouble("the machine's two lists of the finished folder differ")
        self.only(self.c["to"], {r[0] for r in rows})
        for p, _, _, when in timed:
            os.utime(f"{self.c['to']}/{p}", ns=(when, when))
        self.patient(lambda: self.rsync("-a", "--delete", f"{self.c['host']}:{d['folder']}/", f"{self.c['to']}/"))
        out = []
        for name, source in sorted(self.c["relay"].items()):
            with open(source, "rb") as f:
                write(f"{self.c['relay_to']}/{name}", f.read())
            out.append([name, "644", sha_of(f"{self.c['relay_to']}/{name}")])
        return out

    def beside(self, name):
        t0 = time.monotonic()
        d, rows = self.list(f"also/{name}")
        to = self.c["also"][name]
        os.makedirs(to, exist_ok=True)
        came = self.fetch(d["folder"], to, rows)
        self.only(to, {r[0] for r in rows})
        self.say(f"{name}: {len(rows)} files, {came / 1e6:.1f} MB in {time.monotonic() - t0:.1f} s")

    def run(self):
        """Until the folder is whole and what lies beside it is here. Trouble: it will not be."""
        shutil.rmtree(self.c["lists"], ignore_errors=True)
        os.makedirs(self.c["lists"])
        os.makedirs(self.c["to"], exist_ok=True)
        for root in (self.c["to"], *self.c["also"].values()):   # what an earlier run fetched
            for p in files_of(root) if os.path.isdir(root) else ():
                self.have.setdefault(sha_of(f"{root}/{p}"), f"{root}/{p}")
        stages, beside = list(self.c["stages"]), list(self.c["also"])
        while stages:
            ended = os.path.exists(self.c["ended"])   # asked first: what the build listed before its end is seen below
            there = self.patient(self.look)
            now = [("stage", s) for s in stages[:-1] if f"lists/{s}" in there] + [("beside", n) for n in beside if f"also/{n}" in there]
            if not now and stages[:-1] == [] and f"lists/{stages[-1]}" in there:
                now = [("stage", stages[-1])]
            for kind, name in now:
                getattr(self, kind)(name)
                (stages if kind == "stage" else beside).remove(name)
            if not now:
                if ended:
                    raise Trouble(f"the build ended, and it never listed {', '.join(stages)}")
                time.sleep(self.c.get("pause_s", 2))
        shutil.rmtree(self.c["arriving"], ignore_errors=True)


def pull(config):
    with open(config, encoding="utf-8") as f:
        c = json.load(f)
    t0 = time.monotonic()

    def say(text):
        print(f"early files ({time.monotonic() - t0:.0f} s): {text}", flush=True)
    try:
        Pull(c, say).run()
    except (Trouble, OSError) as e:
        say(f"given up: {e}. The files come when the build is done")
        return 3
    say("the release folder is here")
    return 0


if __name__ == "__main__":
    command, rest = sys.argv[1] if len(sys.argv) > 1 else "", sys.argv[2:]
    try:
        if command == "put" and len(rest) >= 3:
            put(*rest[:3], rest[3:])
        elif command == "folder" and len(rest) >= 4:
            folder(*rest[:3], rest[3:])
        elif command == "also" and len(rest) == 5:
            also(*rest)
        elif command == "pull" and len(rest) == 1:
            sys.exit(pull(rest[0]))
        else:
            sys.exit(__doc__)
    except (Trouble, OSError) as e:
        sys.exit(f"early_files.py {command}: {e}")

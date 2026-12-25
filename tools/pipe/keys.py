# SPDX-License-Identifier: MIT
"""What a key is made from: the commit's tree (a dirty one too), folders outside the repository, and the key itself."""
import concurrent.futures
import hashlib
import os
import shutil
import stat
import subprocess
import tempfile

import graph as graphs
from formats import KEY_SCHEMA, PipeError, canonical, infra, outputs_digest


class Tree:
    """A commit's files, or those of the working tree with its changed and new files, without touching either."""

    def __init__(self, repo, scratch):
        self.repo = repo
        self.scratch = scratch
        self.env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        self.env.update(GIT_INDEX_FILE=f"{scratch}/index", GIT_OBJECT_DIRECTORY=f"{scratch}/objects", LC_ALL="C",
                        GIT_OPTIONAL_LOCKS="0")
        self.commit = self.tree = ""
        self.dirty = False
        self.files = {}   # path -> (git mode, blob id)

    @classmethod
    def of(cls, where=".", scratch=None):
        """The working tree around `where`. New objects go to a scratch folder, never into the repository."""
        plain = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        r = subprocess.run(["git", "-C", where, "rev-parse", "--path-format=absolute", "--show-toplevel", "--git-path", "index",
                            "--git-path", "objects"], capture_output=True, text=True, env=plain)
        if r.returncode:
            raise PipeError(f"{os.path.abspath(where)} is not in a git checkout ({r.stderr.strip()}): start pipe inside the repository")
        repo, index, objects = r.stdout.splitlines()
        if scratch is None:
            scratch = tempfile.mkdtemp(prefix="pipe-tree-")
        os.makedirs(f"{scratch}/objects", exist_ok=True)
        t = cls(repo, scratch)
        t.env["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = objects
        if os.path.exists(index):
            shutil.copy2(index, f"{scratch}/index")  # git only looks at files whose time or size changed
        t.commit = t.git("rev-parse", "--verify", "HEAD").strip()
        head = t.git("rev-parse", "HEAD^{tree}").strip()
        # a person's own ignore file and line-end settings must not change what a key is made from
        t.git("-c", "core.excludesFile=", "-c", "core.autocrlf=false", "-c", "core.safecrlf=false", "-c", "core.fsmonitor=false",
              "-c", "advice.addEmbeddedRepo=false", "add", "-A", "--", ".")
        t.tree = t.git("write-tree").strip()
        t.dirty = t.tree != head
        for line in t.git("ls-tree", "-r", "-z", "--full-tree", t.tree).split("\0"):
            if line:
                meta, path = line.split("\t", 1)
                mode, _, blob = meta.split()
                t.files[path] = (mode, blob)
        return t

    def git(self, *args, data=None, raw=False):
        r = subprocess.run(["git", "-C", self.repo, *args], input=data, capture_output=True, env=self.env)
        if r.returncode:
            raise infra(f"git {' '.join(a for a in args if not a.startswith('core.') and a != '-c')[:80]} failed in {self.repo}:\n"
                        f"  {r.stderr.decode(errors='replace').strip()[-600:]}")
        return r.stdout if raw else r.stdout.decode("utf-8", "surrogateescape")

    def read(self, path):
        return self.git("cat-file", "blob", self.files[path][1], raw=True)

    def version(self):
        return self.read("VERSION").decode().strip() if "VERSION" in self.files else ""

    def commit_time(self):
        return int(self.git("show", "-s", "--format=%ct", self.commit).strip())

    def export(self, dest, paths):
        """Writes these files into dest, read only. Submodules are left out: their content is not in this repository."""
        paths = [p for p in paths if self.files[p][0] != "160000"]
        os.makedirs(dest, exist_ok=True)
        if not paths:
            return
        self.git("read-tree", self.tree)
        self.git("checkout-index", "-f", "-z", "--stdin", f"--prefix={dest}/",
                 data="\0".join(paths).encode("utf-8", "surrogateescape") + b"\0")
        for p in paths:
            mode = self.files[p][0]
            if mode != "120000":
                os.chmod(f"{dest}/{p}", 0o555 if mode == "100755" else 0o444)

    def close(self):
        shutil.rmtree(self.scratch, ignore_errors=True)


class Folder:
    """A folder outside the repository that a step reads, declared by content. It is never written to."""

    def __init__(self, name, path):
        self.name = name
        self.path = os.path.realpath(path)
        if not os.path.isdir(self.path):
            raise PipeError(f"--input {name}={path}: no such folder")
        self.files = {}   # path -> (mode, (size, mtime_ns, inode))
        self.sums = {}
        for base, dirs, files in os.walk(self.path, onerror=self._error):
            for n in [*files, *(x for x in dirs if os.path.islink(os.path.join(base, x)))]:
                p = os.path.join(base, n)
                self.files[os.path.relpath(p, self.path)] = self.look(p)

    @staticmethod
    def _error(e):
        raise infra(f"cannot read {e.filename}: {e.strerror}")

    @staticmethod
    def look(p):
        s = os.lstat(p)
        if stat.S_ISLNK(s.st_mode):
            mode = "link"
        elif stat.S_ISREG(s.st_mode):
            mode = "755" if s.st_mode & 0o111 else "644"
        else:
            raise PipeError(f"{p} is neither a file nor a link: it cannot be an input")
        return mode, (s.st_size, s.st_mtime_ns, s.st_ino)

    def hash(self, paths, threads=8):
        todo = [p for p in paths if p not in self.sums]
        todo.sort(key=lambda p: -self.files[p][1][0])
        with concurrent.futures.ThreadPoolExecutor(max(1, threads)) as pool:
            for p, h in zip(todo, pool.map(lambda p: file_hash(os.path.join(self.path, p), self.files[p][0]), todo)):
                self.sums[p] = h
        changed = self.changed(todo)
        if changed:
            raise infra(f"{os.path.join(self.path, changed[0])} changed while it was read: is something still writing the folder?")

    def changed(self, paths):
        """Which of these files are not what they were when the folder was first looked at."""
        out = []
        for p in paths:
            try:
                if self.look(os.path.join(self.path, p)) != self.files[p]:
                    out.append(p)
            except (FileNotFoundError, PipeError):
                out.append(p)
        return out


def file_hash(path, mode="644"):
    if mode == "link":
        return hashlib.sha256(os.fsencode(os.readlink(path))).hexdigest()
    with open(path, "rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def image_of(step, machine):
    """The digest of the build image. Until steps run in it: a build made on this machine counts only here."""
    return f"unsealed:{machine}" if step.kind in ("build", "pack") else "unsealed"


_listed = {}   # digest of a result's outputs -> (graph.Files, {path: output}): many steps ask about the same build


def taken(step, dep, result):
    """The outputs of a dependency that the step takes: all of them, or those that its deps name behind the colon."""
    patterns = dict(step.takes).get(dep)
    if patterns is None:
        return result["outputs"]
    if result["digest"] not in _listed:
        _listed[result["digest"]] = graphs.Files(o["path"] for o in result["outputs"]), {o["path"]: o for o in result["outputs"]}
    files, by_path = _listed[result["digest"]]
    found = {p: files.match(p) for p in patterns}
    empty = [p for p, hits in found.items() if not hits]
    if empty:
        raise PipeError(f"{step.name}: {dep} made no file {empty[0]!r}, which its deps names")
    return [by_path[p] for p in sorted({p for hits in found.values() for p in hits})]


def digests_for(step, results):
    """{dep: digest of what the step takes of it}. results: {dep: its result}"""
    part = dict(step.takes)
    return {d: outputs_digest(taken(step, d, results[d])) if d in part else results[d]["digest"] for d in step.deps}


def material(step, tree, folders, dep_digests, *, image, env=os.environ):
    """The canonical bytes a key is the hash of. dep_digests: {step: output digest} for every step in step.deps."""
    missing = [d for d in step.deps if d not in dep_digests]
    if missing:
        raise ValueError(f"{step.name}: no output digest of {missing}")
    script = step.script
    split = {"times": dict(step.times)} if step.shard not in ("", "sum") else {}  # they decide which units a shard runs
    return canonical({
        "schema": KEY_SCHEMA, "step": step.name, "run": list(step.run), "script": [script, *tree.files[script]],
        "out": list(step.out), "src": [[p, *tree.files[p]] for p in step.src],
        "inputs": {k: [[p, folders[k].files[p][0], folders[k].sums[p]] for p in paths] for k, paths in step.inputs},
        "deps": {d: dep_digests[d] for d in step.deps}, "image": image, "env": {n: env.get(n) for n in step.env},
        "sha256": step.sha256 or None,
        "stamp": {"version": tree.version(), "commit": tree.commit, "date": tree.commit_time(),
                  "tree": tree.tree if tree.dirty else None} if step.stamp else None, **split,
    })


def key_of(data):
    return hashlib.sha256(data).hexdigest()


def differences(old, new):
    """Two key materials (decoded JSON) -> lines that name what changed between them."""
    out = []

    def rows(title, a, b, show):
        for k in sorted(set(a) | set(b)):
            if a.get(k) != b.get(k):
                out.append(f"{title} {k}: " + ("new" if k not in a else "gone" if k not in b else show(a[k], b[k])))

    def file(a, b):
        return "changed" if a[1] != b[1] else f"mode {a[0]} -> {b[0]}"

    for k, title in (("run", "command"), ("out", "outputs"), ("image", "image"), ("sha256", "sha256"), ("schema", "key format")):
        if old.get(k) != new.get(k):
            out.append(f"{title}: {old.get(k)} -> {new.get(k)}")
    by_path = lambda rows_: {r[0]: r[1:] for r in rows_}
    rows("file", by_path(old["src"]), by_path(new["src"]), file)
    for name in sorted(set(old["inputs"]) | set(new["inputs"])):
        rows(f"{name}:", by_path(old["inputs"].get(name, [])), by_path(new["inputs"].get(name, [])), file)
    rows("output of", old["deps"], new["deps"], lambda a, b: f"{a[:12]} -> {b[:12]}")
    rows("environment", old["env"], new["env"], lambda a, b: f"{a!r} -> {b!r}")
    rows("stamp", old["stamp"] or {}, new["stamp"] or {}, lambda a, b: f"{a} -> {b}")
    if old.get("times") != new.get("times"):
        out.append("the times it was split by: changed")
    return out

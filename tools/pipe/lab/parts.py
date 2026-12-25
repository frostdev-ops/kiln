# SPDX-License-Identifier: MIT
"""Parts: what a lab is put together from. A folder with a name, a key and a manifest, read-only, on this machine for good.

    <store>/part/<kind>/<key>/files/...       the part itself
    <store>/part/<kind>/<key>/MANIFEST.json   every file with size, mode and SHA-256; the same on every machine
    <store>/part/<kind>/<key>/SEEN.json       how the files looked here when they were last hashed (size, time, inode)

Kinds: game (Steam build), wine (release tag), prefix, runtime (Kiln as it is installed), labmods, snapshot, world, and tools (files
that no release has). A lab gets hard links to a part's files, so a server that writes through one would change the part. That is
why a part is looked at before each start and after each stop. A changed part is dropped and the run is INFRA: nobody can say what
it ran on.
"""
from concurrent.futures import ThreadPoolExecutor
import contextlib
import errno
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import time

from .play import Broken, Machine

PART_SCHEMA = 1
KINDS = ("game", "wine", "prefix", "runtime", "labmods", "snapshot", "world", "tools")
NAME = re.compile(r"[A-Za-z0-9_][A-Za-z0-9_.@+-]{0,120}")
WHOLE_BYTES = 1 << 30   # parts up to this size are hashed whole once in every run
FULL_DAYS = 1.0         # larger ones once a day; in between a file is hashed when its size, time or inode changed


class Damaged(Machine):
    """A part is not what its manifest says. It is dropped already."""


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode()


def digest_of(files):
    """The one hash of a part: over the sorted [path, mode, sha256 or link target]."""
    return hashlib.sha256(canonical(sorted([p, f["mode"], f.get("sha256") or f["to"]] for p, f in files.items()))).hexdigest()


def file_hash(path):
    with open(path, "rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def _look(path):
    s = os.lstat(path)
    return [s.st_size, s.st_mtime_ns, s.st_ino]


def _walk(root):
    """Every file and link below root, as relative paths with /. A socket or device is a mistake."""
    root = str(root)
    for here, folders, names in os.walk(root):
        for n in [*names, *(d for d in folders if os.path.islink(os.path.join(here, d)))]:
            full = os.path.join(here, n)
            mode = os.lstat(full).st_mode
            if not (stat.S_ISREG(mode) or stat.S_ISLNK(mode)):
                raise Broken(f"{full} is neither a file nor a link")
            yield os.path.relpath(full, root).replace(os.sep, "/"), full


class Part:
    def __init__(self, home, manifest):
        self.home, self.files, self.manifest = home, home / "files", manifest
        self.kind, self.key, self.digest, self.facts = manifest["kind"], manifest["key"], manifest["digest"], manifest["facts"]

    @property
    def name(self):
        return f"{self.kind}/{self.key}"

    def __truediv__(self, rel):
        return self.files / rel


class Parts:
    def __init__(self, store, say=lambda text: None):
        self.root, self.say, self._whole = Path(store).expanduser() / "part", say, set()

    def _home(self, kind, key):
        if kind not in KINDS:
            raise Broken(f"there is no kind of part called {kind!r}; there are {', '.join(KINDS)}")
        if not NAME.fullmatch(key):
            raise Broken(f"{key!r} is no key of a part: letters, digits and . _ @ + - only")
        return self.root / kind / key

    @contextlib.contextmanager
    def lock(self, kind, key, shared=False):
        """One process at a time makes a part; everybody else who needs it waits here and then finds it."""
        self._home(kind, key)
        (self.root / ".lock").mkdir(parents=True, exist_ok=True)
        with open(self.root / ".lock" / f"{kind}~{key}", "a") as f:
            try:
                fcntl.flock(f, (fcntl.LOCK_SH if shared else fcntl.LOCK_EX) | fcntl.LOCK_NB)
            except BlockingIOError:
                self.say(f"part {kind}/{key}: another lab makes it or has it in use, waiting for it")
                fcntl.flock(f, fcntl.LOCK_SH if shared else fcntl.LOCK_EX)
            yield

    # ---- making ----
    def add(self, kind, key, source, facts=None, take=False):
        """Puts the files of a folder into the store under this name. The part appears whole or not at all. take: the folder is ours, move it."""
        with self.lock(kind, key):
            have = self.get(kind, key)
            return have or self._add(kind, key, Path(source), facts or {}, take)

    def made(self, kind, key, make, facts=None):
        """The part, or the one that make(folder) leaves in an empty folder. Two labs that need it make it once."""
        have = self.get(kind, key)
        if have:
            return have
        with self.lock(kind, key):
            have = self.get(kind, key)
            if have:
                return have
            with self._folder() as tmp:
                more = make(tmp)
                return self._add(kind, key, tmp, {**(facts or {}), **(more or {})}, True)

    @contextlib.contextmanager
    def _folder(self):
        tmp = self.root / ".tmp" / f"{os.getpid()}-{os.urandom(5).hex()}"
        try:
            tmp.mkdir(parents=True)
            yield tmp
        except OSError as exc:
            if exc.errno in (errno.ENOSPC, errno.EDQUOT):
                raise Machine(f"the disk of {self.root} is full: make room (pipe lab part list, pipe lab part drop), then start again") from None
            raise
        finally:
            _remove(tmp)

    def _add(self, kind, key, source, facts, take):
        if not source.is_dir():
            raise Broken(f"{source} is no folder")
        home, began = self._home(kind, key), time.monotonic()
        with self._folder() as tmp:
            if take:
                os.rename(source, tmp / "files")
            else:
                shutil.copytree(source, tmp / "files", symlinks=True)
            found = sorted(_walk(tmp / "files"))
            if not found:
                raise Broken(f"{source} holds no file: that is no part")
            files = {}
            for (rel, full), sha in zip(found, _hashes([full for _, full in found])):
                if sha is None:
                    files[rel] = dict(mode="link", size=0, to=os.readlink(full))
                    continue
                mode = 0o555 if os.stat(full).st_mode & 0o100 else 0o444
                os.chmod(full, mode)
                files[rel] = dict(mode=f"{mode:o}", size=os.path.getsize(full), sha256=sha)
            manifest = dict(schema=PART_SCHEMA, kind=kind, key=key, digest=digest_of(files), size=sum(f["size"] for f in files.values()),
                            made=time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), facts=facts, files=files)
            _write(tmp / "MANIFEST.json", manifest)
            _write(tmp / "SEEN.json", dict(at=time.time(), files={rel: _look(full) for rel, full in found}))
            home.parent.mkdir(parents=True, exist_ok=True)
            if home.exists():  # a part that cannot be read (get said so): the new one takes its place
                _remove(home)
            os.rename(tmp, home)
            tmp.mkdir()  # what _folder removes
        self._whole.add(str(home))
        self.say(f"part {kind}/{key}: {len(files)} files, {manifest['size'] / 1e6:.0f} MB, made in {time.monotonic() - began:.1f} s")
        return Part(home, manifest)

    # ---- finding ----
    def get(self, kind, key):
        """The part, or None. Only its manifest is read; `check` looks at the files."""
        home = self._home(kind, key)
        try:
            m = json.loads((home / "MANIFEST.json").read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return None
        if m.get("schema") != PART_SCHEMA:
            raise Machine(f"part {kind}/{key} has format {m.get('schema')!r}, this lab knows {PART_SCHEMA}: drop it (pipe lab part drop {kind}/{key}) and make it again")
        return Part(home, m) if m.get("digest") == digest_of(m["files"]) else None

    def need(self, kind, key, how):
        got = self.get(kind, key)
        if not got:
            raise Machine(f"this machine has no part {kind}/{key}. {how}")
        return got

    def all(self):
        for kind in KINDS:
            for home in sorted((self.root / kind).iterdir()) if (self.root / kind).is_dir() else ():
                got = self.get(kind, home.name) if NAME.fullmatch(home.name) else None
                if got:
                    yield got

    # ---- looking whether it is whole ----
    def check(self, part, when="", whole=None):
        """Raises Damaged, with the file's name, when the part is not what its manifest says; the part is dropped then.

        Every file is compared by size, time and inode with how it was when it was hashed. What differs is hashed. A small part is
        hashed whole once in every run, a large one once a day (or whole = True)."""
        want, seen, bad = part.manifest["files"], self._seen(part), []
        try:
            have = dict(_walk(part.files))
        except OSError as exc:
            raise self._damaged(part, [f"cannot be read ({exc.strerror})"], when) from None
        bad += [f"{rel} is gone" for rel in want if rel not in have] + [f"{rel} is new in it" for rel in have if rel not in want]
        old = time.time() - seen["at"] > FULL_DAYS * 86400
        first = str(part.home) not in self._whole
        whole = whole if whole is not None else first and (old or part.manifest["size"] <= WHOLE_BYTES)
        look = {rel: _look(have[rel]) for rel in want if rel in have}
        ask = [rel for rel in look if whole or look[rel] != seen["files"].get(rel)]
        for rel, sha in zip(ask, _hashes([have[rel] for rel in ask])):
            f = want[rel]
            if sha is None:
                if f["mode"] != "link" or os.readlink(have[rel]) != f["to"]:
                    bad.append(f"{rel} is another link")
            elif sha != f.get("sha256"):
                bad.append(f"{rel} has changed (it had {f['size']} bytes and hash {str(f.get('sha256'))[:12]}, it has {look[rel][0]} bytes and hash {sha[:12]})")
        if bad:
            raise self._damaged(part, bad, when)
        self._whole.add(str(part.home))
        if whole or ask:
            _write(part.home / "SEEN.json", dict(at=time.time() if whole else seen["at"], files=look))
        return dict(files=len(want), hashed=len(ask))

    @staticmethod
    def _seen(part):
        try:
            got = json.loads((part.home / "SEEN.json").read_text(encoding="utf-8"))
            return got if isinstance(got["at"], (int, float)) and isinstance(got["files"], dict) else dict(at=0, files={})
        except (OSError, ValueError, KeyError, TypeError):
            return dict(at=0, files={})

    def _damaged(self, part, bad, when):
        self.drop(part)
        more = f" and {len(bad) - 3} more" if len(bad) > 3 else ""
        return Damaged(f"part {part.name} is damaged{' ' + when if when else ''}: {'; '.join(bad[:3])}{more}. It is dropped; the next run brings it again")

    def drop(self, part):
        """The part is gone at once for everybody who looks for it. Labs that hold links to its files keep those."""
        aside = self.root / ".tmp" / f"dropped-{part.kind}-{os.getpid()}-{os.urandom(4).hex()}"
        aside.parent.mkdir(parents=True, exist_ok=True)
        with contextlib.suppress(FileNotFoundError):
            os.rename(part.home, aside)
        self._whole.discard(str(part.home))
        _remove(aside)

    # ---- putting it into a lab ----
    def lay(self, part, to, copy=(), only=None):
        """The part's files in the folder `to`: hard links, and real copies of what matches `copy` (the server writes to those)."""
        import fnmatch
        to, made = Path(to), set()
        for rel, f in part.manifest["files"].items():
            if only is not None and not any(fnmatch.fnmatch(rel, p) for p in only):
                continue
            src, dst = part.files / rel, to / rel
            if dst.parent not in made:
                dst.parent.mkdir(parents=True, exist_ok=True)
                made.add(dst.parent)
            try:
                if f["mode"] == "link":
                    os.symlink(f["to"], dst)
                elif any(fnmatch.fnmatch(rel, p) for p in copy):
                    shutil.copyfile(src, dst)
                    os.chmod(dst, 0o755 if f["mode"] == "555" else 0o644)
                else:
                    os.link(src, dst)
            except FileExistsError:
                raise Broken(f"{rel} comes from part {part.name} and from another part of the same lab") from None
            except FileNotFoundError:
                raise self._damaged(part, [f"{rel} is gone"], "while a lab was put together") from None
            except OSError as exc:
                if exc.errno == errno.EXDEV:
                    raise Machine(f"the parts ({self.root}) and the runs ({to}) are on two file systems, so files cannot be linked: set PIPE_STORE and "
                                  "PIPE_RUNS to the same one") from None
                if exc.errno in (errno.ENOSPC, errno.EDQUOT):
                    raise Machine(f"the disk of {to} is full") from None
                raise


def _hashes(paths):
    """SHA-256 of each file, None for a link. Several at once: hashing lets other threads run."""
    with ThreadPoolExecutor(4) as pool:
        yield from pool.map(lambda p: None if os.path.islink(p) else file_hash(p), paths)


def _write(path, value):
    tmp = f"{path}.{os.getpid()}.{os.urandom(3).hex()}"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(value, f, ensure_ascii=False)
    os.replace(tmp, path)


def _remove(folder):
    """A folder with read-only files in it."""
    def again(f, path, exc):
        with contextlib.suppress(OSError):
            os.chmod(os.path.dirname(path), 0o755)
            f(path)
    shutil.rmtree(folder, onexc=again)

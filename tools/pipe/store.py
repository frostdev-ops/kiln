# SPDX-License-Identifier: MIT
"""The local store: file bytes by SHA-256, results by step and key. A folder, nothing else.

Several engines may use it at once and any of them may be killed at any moment: everything is written under a temporary
name, synced and renamed. A blob is only given out after its hash was checked; a damaged one is moved aside and is a miss.
"""
import errno
import fcntl
import hashlib
import json
import os
import shutil
import time

from formats import SHA256, STORE_SCHEMA, PipeError, canonical, check_result, infra, write_atomic
from keys import file_hash

DAY = 86400
CAP_GB = 60


class Store:
    def __init__(self, root, create=True):
        """create=False: only looks (pipe plan) and leaves everything as it is; a store that is not there is empty."""
        self.looks = not create
        self.root = os.path.abspath(os.path.expanduser(root))
        self.damaged = []     # hashes whose blob was not what its name says
        self._checked = {}    # path -> stat of a blob whose hash this process has checked
        fmt = f"{self.root}/format"
        try:
            with open(fmt, encoding="utf-8") as f:
                have = f.read().strip()
        except FileNotFoundError:
            if not create:
                return
            if any(os.path.isdir(f"{self.root}/{d}") for d in ("blob", "rec")):
                raise PipeError(f"{self.root} holds a store without its format file: move the folder away, or point PIPE_STORE elsewhere") from None
            os.makedirs(self.root, exist_ok=True)
            write_atomic(fmt, f"{STORE_SCHEMA}\n".encode())
            have = str(STORE_SCHEMA)
        if have != str(STORE_SCHEMA):
            raise PipeError(f"the store {self.root} has format {have!r}, this pipe knows {STORE_SCHEMA}: use the pipe that made it, "
                            f"or point PIPE_STORE at another folder")
        if create:
            for d in ("blob", "rec", "tmp", "lock", "cache", "part"):
                os.makedirs(f"{self.root}/{d}", exist_ok=True)

    # ------------------------------------------------------------ bytes

    def _path(self, sha):
        if not SHA256.fullmatch(sha):
            raise ValueError(f"not a SHA-256: {sha!r}")
        return f"{self.root}/blob/{sha[:2]}/{sha}"

    def tmp(self):
        """A name for a new file that becomes a blob, or goes."""
        return f"{self.root}/tmp/{os.getpid()}-{os.urandom(6).hex()}"

    def adopt(self, tmp, sha):
        """Keeps a file written under tmp(), whose hash the writer has checked while writing."""
        self._settle(tmp, self._path(sha))

    def put_bytes(self, data):
        sha = hashlib.sha256(data).hexdigest()
        path = self._path(sha)
        if not self._there(path, len(data)):
            tmp = self.tmp()
            try:
                with open(tmp, "xb") as f:
                    f.write(data)
                self._settle(tmp, path)
            finally:
                gone(tmp)
        return sha

    def put_file(self, path, sha=None):
        """Keeps a file nobody writes to any more. Returns (sha256, size). The file itself may become read only (it is linked)."""
        sha = sha or file_hash(path)
        size, to = os.path.getsize(path), self._path(sha)
        if not self._there(to, size):
            tmp = self.tmp()
            try:
                link_or_copy(path, tmp)
                self._settle(tmp, to)
            finally:
                gone(tmp)
        return sha, size

    def _there(self, path, size):
        try:
            if os.path.getsize(path) == size:
                _touch(path)
                return True
        except FileNotFoundError:
            pass
        return False

    def _settle(self, tmp, path):
        os.chmod(tmp, 0o444)
        fd = os.open(tmp, os.O_RDONLY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        os.replace(tmp, path)
        _touch(path)

    def get(self, sha):
        """Path of the bytes, or None. Never write to it."""
        path = self._path(sha)
        try:
            seen = _stat(path)
            if self._checked.get(path) == seen:
                return path
            if file_hash(path) != sha:
                self._set_aside(sha, path)
                return None
        except FileNotFoundError:
            return None
        except OSError as e:
            if e.errno == errno.EIO:  # the disk itself gives up on this file
                self.damaged.append(sha)
                return None
            raise
        if not self.looks:
            _touch(path)
        self._checked[path] = seen
        return path

    def _set_aside(self, sha, path):
        self.damaged.append(sha)
        if self.looks:
            return
        os.makedirs(f"{self.root}/damaged", exist_ok=True)
        try:
            os.replace(path, f"{self.root}/damaged/{sha}.{int(time.time())}")
        except FileNotFoundError:
            pass

    def read(self, sha):
        path = self.get(sha)
        if path is None:
            return None
        with open(path, "rb") as f:
            return f.read()

    # ------------------------------------------------------------ results

    def put_result(self, r):
        check_result(r)
        folder = f"{self.root}/rec/{r['step']}"
        os.makedirs(folder, exist_ok=True)
        write_atomic(f"{folder}/{r['key']}.json", json.dumps(r, ensure_ascii=False, indent=1).encode() + b"\n")

    def result(self, step, key):
        """The record, or None: not there, damaged, or of another format."""
        return self._record(f"{self.root}/rec/{step}/{key}.json", step)

    @staticmethod
    def _record(path, step):
        try:
            with open(path, "rb") as f:
                r = check_result(json.loads(f.read()))
            return r if r["step"] == step and os.path.basename(path) == f"{r['key']}.json" else None
        except (FileNotFoundError, ValueError, PipeError):
            return None

    def last(self, step, n=1, verdict=None, cls=None):
        """The newest n records of a step, newest first."""
        folder = f"{self.root}/rec/{step}"
        try:
            names = [e for e in os.scandir(folder) if e.name.endswith(".json")]
        except FileNotFoundError:
            return []
        out = []
        for e in sorted(names, key=lambda e: -_mtime(e.path)):
            r = self._record(e.path, step)
            if r and (verdict is None or r["verdict"] == verdict) and (cls is None or r["class"] == cls):
                out.append(r)
                if len(out) == n:
                    break
        return out

    def usable(self, r):
        """A PASS whose every output is still here, whole."""
        return r["verdict"] == "PASS" and all(self.get(o["sha256"]) for o in r["outputs"])

    def lay_out(self, r, folder):
        """Puts a result's outputs into a folder, read only. False if a blob is missing or damaged: make them again."""
        for o in r["outputs"]:
            blob, to = self.get(o["sha256"]), os.path.join(folder, o["path"])
            if blob is None:
                return False
            os.makedirs(os.path.dirname(to), exist_ok=True)
            if o["mode"] == "link":
                with open(blob, "rb") as f:
                    os.symlink(os.fsdecode(f.read()), to)
            elif o["mode"] == "755":  # a link would share the blob's mode
                shutil.copyfile(blob, to)
                os.chmod(to, 0o555)
            else:
                link_or_copy(blob, to)
        return True

    def cache(self, name, image):
        path = f"{self.root}/cache/{name}/{hashlib.sha256(image.encode()).hexdigest()[:16]}"
        os.makedirs(path, exist_ok=True)
        return path

    # ------------------------------------------------------------ several engines, and room

    def try_lock(self, *what):
        """A lock that ends with this process. None if somebody else has it."""
        name = hashlib.sha256(canonical(list(what))).hexdigest()[:32]
        fd = os.open(f"{self.root}/lock/{name}", os.O_RDWR | os.O_CREAT, 0o644)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            return fd
        except BlockingIOError:
            os.close(fd)
            return None

    def trim(self):
        """Removes what was not used for longest until the store is under its cap (GB, in the file `cap`). What was used in the
        last day stays, so a running engine loses nothing; and a blob that is gone is only a miss."""
        fd = self.try_lock("trim")
        if fd is None:
            return 0
        try:
            for e in os.scandir(f"{self.root}/tmp"):
                if time.time() - _mtime(e.path) > DAY:
                    gone(e.path)
            try:
                with open(f"{self.root}/cap", encoding="utf-8") as f:
                    cap = float(f.read()) * 1e9
            except FileNotFoundError:
                cap = CAP_GB * 1e9
            except ValueError:
                raise PipeError(f"{self.root}/cap must hold one number, the store's size in GB") from None
            blobs = []
            for a in os.scandir(f"{self.root}/blob"):
                for e in os.scandir(a.path):
                    s = e.stat()
                    blobs.append((s.st_atime, s.st_size, e.path))
            total, freed = sum(b[1] for b in blobs), 0
            for when, size, path in sorted(blobs):
                if total - freed <= cap or time.time() - when < DAY:
                    break
                gone(path)
                freed += size
            return freed
        finally:
            os.close(fd)


def link_or_copy(src, to):
    try:
        os.link(src, to)
    except OSError as e:
        if e.errno not in (errno.EXDEV, errno.EPERM, errno.EMLINK, errno.EOPNOTSUPP):
            raise
        shutil.copyfile(src, to)
        shutil.copystat(src, to)


def free_bytes(path):
    s = os.statvfs(path)
    return s.f_bavail * s.f_frsize


def disk_full(e, where):
    return infra(f"the disk of {where} is full ({e.strerror}): make room, then start the same command again; what is done stays done")


def _stat(path):
    s = os.stat(path)
    return s.st_ino, s.st_size, s.st_mtime_ns


def _touch(path):
    """Notes the use in the access time. The time of change stays: a step's inputs are links to these files and are compared by it."""
    try:
        os.utime(path, ns=(time.time_ns(), os.stat(path).st_mtime_ns))
    except (FileNotFoundError, PermissionError):
        pass


def _mtime(path):
    try:
        return os.stat(path).st_mtime
    except FileNotFoundError:
        return 0.0


def gone(path):
    try:
        os.unlink(path)
    except FileNotFoundError:
        pass

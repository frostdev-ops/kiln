# SPDX-License-Identifier: MIT
"""Starts one command, watches its limits, and ends everything it started: also what called setsid, or was left behind by a
parent that ended. execute.run_step starts it, one process per step, inside a systemd scope where there is one.

stdin:  one line of JSON (the task), then silence. When stdin closes, the engine is gone or wants the step ended.
stdout: one line of JSON (how it ended), after nothing of the step is alive any more.
"""
import ctypes
import json
import os
import select
import signal
import subprocess
import sys
import time

PR_SET_CHILD_SUBREAPER = 36
PAGE = os.sysconf("SC_PAGE_SIZE")
GRACE_S = 0.5            # for helpers that end by themselves right after the command, a `tee` for example
FULL = 8 << 20           # a disk with less free than this is full


def subreaper():
    """Orphans below this process become its children instead of init's, so they can be found and ended."""
    libc = ctypes.CDLL(None, use_errno=True)
    if libc.prctl(PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0):
        raise OSError(ctypes.get_errno(), "prctl(PR_SET_CHILD_SUBREAPER)")


def processes():
    """{pid: (parent, start time)} of everything on the machine that this user may see."""
    out = {}
    for name in os.listdir("/proc"):
        if name.isdigit():
            try:
                with open(f"/proc/{name}/stat", "rb") as f:
                    rest = f.read().rpartition(b")")[2].split()
            except (FileNotFoundError, ProcessLookupError):
                continue
            if rest[0] != b"Z":
                out[int(name)] = (int(rest[1]), int(rest[19]))
    return out


def below(root):
    """{pid: start time} of all living descendants of a process."""
    all_, children = processes(), {}
    for pid, (parent, _) in all_.items():
        children.setdefault(parent, []).append(pid)
    out, todo = {}, [root]
    while todo:
        for pid in children.get(todo.pop(), ()):
            if pid not in out:
                out[pid] = all_[pid][1]
                todo.append(pid)
    return out


def end(pid, started):
    """SIGKILL, unless the number belongs to another process by now."""
    try:
        fd = os.pidfd_open(pid)
    except ProcessLookupError:
        return
    try:
        with open(f"/proc/{pid}/stat", "rb") as f:
            if int(f.read().rpartition(b")")[2].split()[19]) == started:
                signal.pidfd_send_signal(fd, signal.SIGKILL)
    except (FileNotFoundError, ProcessLookupError, PermissionError):
        pass
    finally:
        os.close(fd)


class Group:
    """What the step started: this process's descendants, and in a scope of its own also the scope's other members."""

    def __init__(self, scope):
        self.folder = None
        if scope:
            with open("/proc/self/cgroup", encoding="utf-8") as f:
                path = next((line[3:].strip() for line in f if line.startswith("0::")), "")
            if path.endswith(scope):
                self.folder = f"/sys/fs/cgroup{path}"
        self.cpu0, self.own = self._cpu(), 0
        self.own = self.memory() if self.folder else 0   # this watcher lives in the scope too

    def _read(self, name):
        try:
            with open(f"{self.folder}/{name}", encoding="ascii") as f:
                return dict(line.split()[:2] for line in f if len(line.split()) >= 2)
        except (FileNotFoundError, OSError):
            return {}

    def _cpu(self):
        return int(self._read("cpu.stat").get("usage_usec", 0)) / 1e6 if self.folder else 0.0

    def members(self):
        found = below(os.getpid())
        if self.folder:
            try:
                with open(f"{self.folder}/cgroup.procs", encoding="ascii") as f:
                    pids = {int(x) for x in f.read().split()} - set(found) - {os.getpid()}
            except OSError:
                pids = set()
            if pids:
                all_ = processes()
                found.update({p: all_[p][1] for p in pids if p in all_})
        return found

    def memory(self):
        """Bytes in use that are not file cache."""
        if self.folder:
            stat = self._read("memory.stat")
            if "anon" in stat:
                return int(stat["anon"]) + int(stat.get("shmem", 0)) - self.own
        total = 0
        for pid in below(os.getpid()):
            try:
                with open(f"/proc/{pid}/statm", encoding="ascii") as f:
                    v = f.read().split()
                total += (int(v[1]) - int(v[2])) * PAGE
            except (FileNotFoundError, ProcessLookupError):
                pass
        return total

    def killed_for_memory(self):
        return bool(self.folder) and int(self._read("memory.events").get("oom_kill", 0)) > 0

    def cpu(self):
        if self.folder:
            return self._cpu() - self.cpu0
        t = os.times()
        return t.children_user + t.children_system


def reap():
    """Collects ended children. {pid: wait status}"""
    out = {}
    while True:
        try:
            pid, status = os.waitpid(-1, os.WNOHANG)
        except ChildProcessError:
            return out
        if pid == 0:
            return out
        out[pid] = status


def clear(group, wait_s=20.0):
    """Ends every member and waits until none is left. Returns those that could not be ended."""
    until = time.monotonic() + wait_s
    while True:
        reap()
        members = group.members()
        if not members or time.monotonic() > until:
            return members
        for pid, started in members.items():
            end(pid, started)
        time.sleep(0.005)


def free(paths):
    out = []
    for p in paths:
        try:
            s = os.statvfs(p)
            out.append(s.f_bavail * s.f_frsize)
        except OSError:
            pass
    return min(out, default=FULL)


def main():
    task = json.loads(sys.stdin.buffer.raw.readline())
    subreaper()
    for s in (signal.SIGINT, signal.SIGHUP):
        signal.signal(s, signal.SIG_IGN)
    ended = []
    signal.signal(signal.SIGTERM, lambda *_: ended.append("stopped"))
    group = Group(task["scope"])
    began = time.monotonic()
    out = {"why": "exit", "exit": None, "signal": 0, "left": 0, "note": ""}
    with open(task["log"], "ab") as log:
        try:
            child = subprocess.Popen(task["argv"], cwd=task["cwd"], env=task["env"], stdin=subprocess.DEVNULL, stdout=log,
                                     stderr=log, start_new_session=True)
        except OSError as e:
            out.update(why="machinery", note=f"cannot start {task['argv'][0]}: {e.strerror}")
            print(json.dumps(out), flush=True)
            return
    gate = select.poll()
    gate.register(0, select.POLLIN | select.POLLHUP)
    main_fd = os.pidfd_open(child.pid)
    gate.register(main_fd, select.POLLIN)
    limit, longest = task["ram_mb"] << 20, 0.1 if group.folder else 0.25  # without a scope a look costs a walk through /proc
    peak, least, status, pause = 0, free(task["disks"]), None, 0.01
    while status is None and not ended:
        for fd, _ in gate.poll(pause * 1000):
            if fd == 0:
                ended.append("stopped")
        pause = min(pause * 2, longest)
        used = group.memory()
        peak, least = max(peak, used), min(least, free(task["disks"]))
        status = reap().get(child.pid)
        if status is None and used > limit:
            ended.append("memory")
        if status is None and time.monotonic() - began > task["limit_s"]:
            ended.append("limit")
    out["wall_s"] = round(time.monotonic() - began, 3)
    if not ended:
        out["exit"] = os.WEXITSTATUS(status) if os.WIFEXITED(status) else None
        if os.WIFSIGNALED(status):
            out.update(why="signal", signal=os.WTERMSIG(status))
        until = time.monotonic() + GRACE_S
        while group.members() and time.monotonic() < until:
            time.sleep(0.02)
            reap()
        out["left"] = len(group.members())
    stuck = clear(group)
    if group.killed_for_memory():
        ended.insert(0, "memory")
    if ended:
        out.update(why=ended[0], exit=None)
    elif out["exit"] != 0 and min(least, free(task["disks"])) < FULL:
        out["why"] = "disk"
    if stuck:
        out.update(why="machinery", note=f"{len(stuck)} processes cannot be ended: {', '.join(map(str, list(stuck)[:8]))}")
    import resource
    biggest = resource.getrusage(resource.RUSAGE_CHILDREN).ru_maxrss // 1024
    out.update(cpu_s=round(group.cpu(), 3), peak_mb=max(peak >> 20, biggest))
    print(json.dumps(out), flush=True)


if __name__ == "__main__":
    main()

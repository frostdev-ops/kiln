# SPDX-License-Identifier: MIT
"""`pipe hold`: starts a run that outlives the connection it was started over, and waits for its end.

The engine gets a checkout of its own beside the runs and a systemd unit of its own. If the connection ends, only this program
ends; the engine goes on. Started again with the same post box, it finds the engine and waits again.
"""
import os
import subprocess
import sys
import time

import execute
import post as posts
import runs
from formats import PipeError, infra

OURS = (b"tools/pipe/", b"tools/release/lib/")
STARTS = 3       # an engine that dies without an answer is started again, it goes on where it was
UP_S = float(os.environ.get("PIPE_UP_S", 60))


def checkout(repo, commit, folder):
    """The folder the connection's job works in belongs to that job, so the engine gets a checkout of its own. Only the engine's own
    files are written out: it takes every other file from git, and git is told that they are left out on purpose."""
    def git(where, *args, data=None):
        r = subprocess.run(["git", "-C", where, *args], input=data, capture_output=True)
        if r.returncode:
            raise infra(f"no checkout of {commit[:12]} in {folder}: {r.stderr.decode(errors='replace').strip()[-300:]}")
        return r.stdout
    if os.path.exists(f"{folder}.whole"):
        have = git(folder, "rev-parse", "HEAD").decode().strip()
        if have != commit:
            raise PipeError(f"{folder} holds the commit {have[:12]}, not {commit[:12]}: this unit name belongs to another run")
        return
    execute.make_away(folder)
    os.makedirs(os.path.dirname(folder), exist_ok=True)
    git(repo, "worktree", "prune")
    git(repo, "worktree", "add", "--detach", "--force", "--no-checkout", folder, commit)
    git(folder, "read-tree", "HEAD")
    names = git(folder, "ls-files", "-z").split(b"\0")[:-1]
    ours = [n for n in names if n.startswith(OURS)]
    git(folder, "update-index", "-z", "--skip-worktree", "--stdin", data=b"\0".join(n for n in names if not n.startswith(OURS)) + b"\0")
    git(folder, "checkout-index", "-f", "-z", "--stdin", data=b"\0".join(ours) + b"\0")
    with open(f"{folder}.whole", "w", encoding="ascii"):
        pass


def start(unit, folder, argv, log):
    """Detached: a unit of this user's systemd, which stays when nobody is logged in. PIPE_DETACH=process: a plain process."""
    env = {k: v for k, v in os.environ.items() if k in ("PATH", "HOME", "LANG", "USER") or k.startswith("PIPE_") and k != "PIPE_MARK"}
    command = [sys.executable, f"{folder}/tools/pipe/pipe", *argv]
    if os.environ.get("PIPE_DETACH") == "process":
        with open(log, "ab") as f:
            subprocess.Popen(command, cwd=folder, env=env, stdin=subprocess.DEVNULL, stdout=f, stderr=f, start_new_session=True)
        return
    user = env["USER"] if "USER" in env else str(os.getuid())
    subprocess.run(["sudo", "-n", "loginctl", "enable-linger", user], stdin=subprocess.DEVNULL, capture_output=True)
    here = {**os.environ, "XDG_RUNTIME_DIR": os.environ.get("XDG_RUNTIME_DIR") or f"/run/user/{os.getuid()}"}
    for _ in range(50):   # the user's systemd comes up with the first login or with lingering
        if os.path.exists(f"{here['XDG_RUNTIME_DIR']}/bus"):
            break
        time.sleep(0.1)
    words = ["systemd-run", "--user", "--quiet", "--collect", f"--unit={unit}", f"--working-directory={folder}", "-p", "KillMode=mixed",
             "-p", "TimeoutStopSec=60", "-p", f"StandardOutput=append:{log}", "-p", f"StandardError=append:{log}"]
    r = subprocess.run([*words, *(f"--setenv={k}={v}" for k, v in env.items()), "--", *command], env=here, stdin=subprocess.DEVNULL,
                       capture_output=True, text=True)
    if r.returncode:
        raise infra(f"systemd did not start the run as a unit of its own, and it must outlive this connection: {r.stderr.strip()[-300:]}")


def hold(folder, unit, argv, repo, commit, say=print):
    """Until the engine has given an answer. Its answer is in the run; this returns 0 when there is one."""
    post = posts.Post(folder)
    place = os.path.abspath(os.path.expanduser(os.environ.get("PIPE_RUNS") or "~/kiln-runs"))
    trees = f"{place}/.trees/{unit}"
    for n in range(STARTS + 1):
        if not post.held() and post.end() is None:
            if n == STARTS:
                break
            checkout(repo, commit, trees)
            say(f"starts {unit}" + (" again: its engine ended without an answer" if n else ""))
            start(unit, trees, argv, f"{post.folder}/engine.log")
            until = time.monotonic() + UP_S
            while not post.held() and post.end() is None and time.monotonic() < until:
                time.sleep(0.05)
        while post.held():
            time.sleep(0.5)
        if post.end() is not None:
            say(f"{unit} has ended")
            return 0
    try:
        with open(f"{post.folder}/engine.log", encoding="utf-8", errors="replace") as f:
            last = f.read()[-1500:]
    except FileNotFoundError:
        last = ""
    raise infra(f"the engine of {unit} was started {STARTS} times and ended without an answer each time. Its last words:\n{last}")


def tidy(repo, days=runs.KEEP_DAYS):
    """Post boxes and checkouts of runs that ended long ago."""
    place = os.path.abspath(os.path.expanduser(os.environ.get("PIPE_RUNS") or "~/kiln-runs"))
    gone = 0
    for kind in (".post", ".trees"):
        for e in os.scandir(f"{place}/{kind}") if os.path.isdir(f"{place}/{kind}") else ():
            if time.time() - e.stat().st_mtime > days * 86400 and not (kind == ".post" and posts.Post(e.path).held()):
                execute.make_away(e.path)
                gone += 1
    if gone:
        subprocess.run(["git", "-C", repo, "worktree", "prune"], capture_output=True)

# SPDX-License-Identifier: MIT
"""Shared by the tests: a made-up repository in a temporary folder, and the engine started on it as a person would."""
import json
import os
import subprocess
import sys
import tempfile
import textwrap
import unittest

PIPE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if PIPE not in sys.path:
    sys.path.insert(0, PIPE)

GIT = {"GIT_AUTHOR_NAME": "t", "GIT_AUTHOR_EMAIL": "t@example.invalid", "GIT_COMMITTER_NAME": "t",
       "GIT_COMMITTER_EMAIL": "t@example.invalid", "GIT_AUTHOR_DATE": "2026-01-02T03:04:05Z",
       "GIT_COMMITTER_DATE": "2026-01-02T03:04:05Z", "GIT_CONFIG_GLOBAL": "/dev/null", "GIT_CONFIG_SYSTEM": "/dev/null"}


class MadeUp(unittest.TestCase):
    """self.repo is an empty git repository, self.home holds the store and the runs."""

    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory(prefix="pipe-test-", ignore_cleanup_errors=True)
        self.addCleanup(self._tmp.cleanup)
        self.home = os.path.realpath(self._tmp.name)
        self.repo = f"{self.home}/repo"
        self.store, self.runs = f"{self.home}/store", f"{self.home}/runs"
        os.makedirs(self.repo)
        self.git("init", "-q", "-b", "main")

    def git(self, *args):
        return subprocess.run(["git", "-C", self.repo, *args], check=True, capture_output=True, text=True,
                              env={**os.environ, **GIT}).stdout.strip()

    def write(self, path, text, mode=None):
        full = f"{self.repo}/{path}"
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "w", encoding="utf-8") as f:
            f.write(textwrap.dedent(text).lstrip("\n"))
        if mode or path.endswith(".sh"):
            os.chmod(full, mode or 0o755)

    def steps(self, text, settings='unnamed_paths = "off"'):
        self.write("pipeline/steps.toml", f"schema = 1\n[settings]\n{settings}\n" + textwrap.dedent(text))

    def commit(self, message="change"):
        self.git("add", "-A")
        self.git("commit", "-q", "--allow-empty", "-m", message)

    def env(self, **more):
        env = {k: v for k, v in os.environ.items() if not k.startswith(("PIPE_", "GIT_"))}
        return {**env, **GIT, "PIPE_STORE": self.store, "PIPE_RUNS": self.runs, "PIPE_MACHINE": "box", "PIPE_CLASS": "test", **more}

    def pipe(self, *args, want=None, timeout=60, cwd=None, **env):
        """Runs the command. want: the exit code it must have."""
        r = subprocess.run([sys.executable, f"{PIPE}/pipe", *args], cwd=cwd or self.repo, env=self.env(**env), text=True,
                           stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=timeout)
        if want is not None and r.returncode != want:
            self.fail(f"pipe {' '.join(args)} ended {r.returncode}, not {want}:\n{r.stdout}")
        return r

    def result(self, step, run=None):
        """The result of a step in the newest run (or the one named)."""
        run = run or self.newest_run()
        with open(f"{self.runs}/{run}/steps/{step.replace('/', '~')}/result.json", encoding="utf-8") as f:
            return json.load(f)

    def newest_run(self):
        found = [e for e in os.scandir(self.runs) if e.is_dir() and os.path.exists(f"{e.path}/plan.json")]
        return max(found, key=lambda e: os.stat(f"{e.path}/plan.json").st_mtime_ns).name

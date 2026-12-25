# SPDX-License-Identifier: MIT
"""Runs a plan's steps on this machine."""
import dataclasses
import threading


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


def run_step(step, view, out, limits):
    """The one place where a step is started: graph.Step, View, an empty folder for outputs, Limits -> Ended."""
    raise NotImplementedError

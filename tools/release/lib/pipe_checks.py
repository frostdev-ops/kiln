#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""What a run of the release checks in tools/pipe leaves for release.sh (pipe-checks.sh calls this; PIPE_STORE, PIPE_RUNS: where it ran).

usage: pipe_checks.py TOOLS_PIPE TARGET EXIT_CODE SINCE CHECKS_DIR LOG

Prints what every step printed, for release.log: indented, so that no line of a step looks like a check's result. Writes
CHECKS_DIR/TARGET.results: one PASS or FAIL line per check, in the target's order; an answer that is neither (INFRA, UNSURE, BROKEN,
NOT RUN) is a FAIL that names it. Puts the logs and pictures of the start tests into CHECKS_DIR/start-ubuntu22[-nexus].
It ends well only if that file is there, whole, and from a run that was at work after SINCE (seconds since 1970): the last run in
PIPE_RUNS may be the one of an earlier try, when tools/pipe could not start this time. LOG is only named in the lines."""
import datetime
import os
import sys

START = {"check-ubuntu-direct": "start-ubuntu22", "check-ubuntu-nexus": "start-ubuntu22-nexus"}


def results(lines, code, log="release.log"):
    """The engine's lines as release.sh's. A run that did not end well, or that looked at nothing, is never all PASS."""
    out = []
    for line in lines:
        word, _, text = line.partition("  ")
        out.append(line if word == "PASS" else f"FAIL  {text} (see {log})" if word == "FAIL" else f"FAIL  {text} [{word}] (see {log})")
    if (code or not out) and not any(x.startswith("FAIL") for x in out):
        out.append(f"FAIL  the checks in tools/pipe ended with exit code {code}" + ("" if out else " and looked at nothing") + f" (see {log})")
    return out


def at_work(run, since):
    """Did an engine begin or end this run after that time? (It may have begun before: a second command follows an engine that is still at it.)"""
    return any(e["ev"] in ("begin", "done") and datetime.datetime.fromisoformat(e["t"]).timestamp() >= since - 0.001 for e in run.events())


def main(tools, target, code, since, checks, log):
    sys.path.insert(0, tools)
    import report
    import runs
    from formats import PipeError, write_atomic
    from store import Store
    try:
        run, store = runs.Runs(os.environ["PIPE_RUNS"]).find(None), Store(os.environ["PIPE_STORE"], create=False)
        plan = run.plan()
    except PipeError as e:
        raise SystemExit(f"pipe_checks.py: {e}") from None
    if plan["target"] != target or not at_work(run, float(since)):
        raise SystemExit(f"pipe_checks.py: tools/pipe did not start on {target}: the last run, {run.name}, is an earlier one")
    for s in plan["steps"]:
        r = run.result(s["step"])
        if r is None:
            continue
        print(f"-- {s['step']}: {r['verdict']}, {r['wall_s']:.1f} s")
        for line in report.log(run, s["step"], store).splitlines():
            print("  | " + line)
        if s["step"] in START and not store.lay_out(r, os.path.join(checks, START[s["step"]])):
            print(f"  | (its pictures and logs are no longer in {os.environ['PIPE_STORE']})")
    sys.stdout.flush()
    write_atomic(os.path.join(checks, target + ".results"), "".join(x + "\n" for x in results(report.check_lines(run), int(code), log)).encode())


if __name__ == "__main__":
    if len(sys.argv) != 7:
        sys.exit("usage: pipe_checks.py TOOLS_PIPE TARGET EXIT_CODE SINCE CHECKS_DIR LOG")
    main(*sys.argv[1:])

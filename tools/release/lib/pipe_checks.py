#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""What a run of the release checks in tools/pipe leaves for release.sh (pipe-checks.sh calls this; PIPE_STORE, PIPE_RUNS: where it ran).

usage: pipe_checks.py TOOLS_PIPE TARGET EXIT_CODE CHECKS_DIR

Prints what every step printed, for release.log: indented, so that no line of a step looks like a check's result. Writes
CHECKS_DIR/TARGET.results: one PASS or FAIL line per check, in the target's order; an answer that is neither (INFRA, UNSURE, BROKEN,
NOT RUN) is a FAIL that names it. Puts the logs and pictures of the start tests into CHECKS_DIR/start-ubuntu22[-nexus]."""
import os
import sys

START = {"check-ubuntu-direct": "start-ubuntu22", "check-ubuntu-nexus": "start-ubuntu22-nexus"}


def results(lines, code):
    """The engine's lines as release.sh's. A run that did not end well is never all PASS."""
    out = []
    for line in lines:
        word, _, text = line.partition("  ")
        out.append(line if word in ("PASS", "FAIL") else f"FAIL  {text} [{word}]")
    if code and not any(x.startswith("FAIL") for x in out):
        out.append(f"FAIL  the checks in tools/pipe ended with exit code {code}")
    return out


def main(tools, target, code, checks):
    sys.path.insert(0, tools)
    import report
    import runs
    from store import Store
    run, store = runs.Runs(os.environ["PIPE_RUNS"]).find(None), Store(os.environ["PIPE_STORE"], create=False)
    plan = run.plan()
    if plan["target"] != target:
        raise SystemExit(f"pipe_checks.py: the last run is one of {plan['target']}, not of {target}: tools/pipe did not start")
    for s in plan["steps"]:
        r = run.result(s["step"])
        if r is None:
            continue
        print(f"-- {s['step']}: {r['verdict']}, {r['wall_s']:.1f} s")
        for line in report.log(run, s["step"], store).splitlines():
            print("  | " + line)
        if s["step"] in START and not store.lay_out(r, os.path.join(checks, START[s["step"]])):
            print(f"  | (its pictures and logs are no longer in {os.environ['PIPE_STORE']})")
    with open(os.path.join(checks, target + ".results"), "w", encoding="utf-8") as f:
        f.writelines(x + "\n" for x in results(report.check_lines(run), int(code)))


if __name__ == "__main__":
    if len(sys.argv) != 5:
        sys.exit("usage: pipe_checks.py TOOLS_PIPE TARGET EXIT_CODE CHECKS_DIR")
    main(*sys.argv[1:])

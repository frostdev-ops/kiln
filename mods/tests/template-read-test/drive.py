#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""kiln.world's template read on a dedicated lab server without players, over several starts.

    tools/run lab <worktree> --name tplread --kiln-out <dir> --no-start --mod mods/tests/template-read-test \\
        --timeout 1500 --out <dir> -- python3 -I mods/tests/template-read-test/drive.py --starts 3

Prints the mod's lines and "RESULT passed" (exit 0) or "RESULT failed" (1). A server that ends by itself is a failure: its
exit code and the first lines of .NET's report are printed, the logs are kept as <out>/start<n>.*.
"""
import argparse
import os
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
ap = argparse.ArgumentParser()
ap.add_argument("--starts", type=int, default=3)
a = ap.parse_args()
lab, name = Path(os.environ["KILN_LAB_DIR"]), os.environ["KILN_LAB_NAME"]
out = Path(os.environ.get("KILN_LAB_OUT", "."))
klog, wine, data = lab / "kiln/logs/kiln.log", lab.parent / f"{name}.wine.log", lab / "kiln/data/template-read-test"


def ctl(op):
    tool = os.environ.get("KILN_LAB_CTL")
    cmd = [tool, op] if tool else [str(ROOT / "tools/lab/lab.sh"), op, name]
    return subprocess.run(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, text=True)


failed = 0
for n in range(1, a.starts + 1):
    klog.unlink(missing_ok=True)
    print(f"{time.strftime('%H:%M:%S')} start {n}", flush=True)
    if ctl("start").returncode:
        sys.exit("the server didn't start")
    shown, end, verdict = 0, time.time() + 420, "did not finish in 420 s"
    while time.time() < end:
        text = klog.read_bytes().decode("utf-8", "replace").replace("\r", "") if klog.exists() else ""
        got = re.findall(r"template-read-test: (PASS|FAIL|INFO|END) (.*)", text)
        for kind, what in got[shown:]:
            print(f"  {kind} {what}", flush=True)
        shown = len(got)
        if got and got[-1][0] == "END":
            verdict = "" if got[-1][1] == "0 failed" else got[-1][1]
            break
        if not re.search(r"\d", ctl("pid").stdout):
            time.sleep(3)
            code = lab / "kiln/state/exit-code.txt"
            report = wine.read_text(errors="replace").splitlines() if wine.exists() else []
            at = max((i for i, ln in enumerate(report) if "Fatal error" in ln), default=None)
            verdict = f"THE SERVER ENDED, exit code {code.read_text().strip() if code.exists() else 'not written'}"
            for ln in report[at:at + 8] if at is not None else []:
                print("   |", ln, flush=True)
            break
        time.sleep(1)
    ctl("stop")
    for f, to in ((klog, "kiln.log"), (wine, "wine.log")):
        if f.exists():
            shutil.copy(f, out / f"start{n}.{to}")
    if data.is_dir():
        for f in data.glob("*.tsv"):
            shutil.copy(f, out / f.name)
    print(f"{time.strftime('%H:%M:%S')} start {n}: {verdict or 'passed'}", flush=True)
    failed += bool(verdict)
print(f"RESULT {'failed' if failed else 'passed'}: {a.starts - failed} of {a.starts} starts passed", flush=True)
sys.exit(1 if failed else 0)

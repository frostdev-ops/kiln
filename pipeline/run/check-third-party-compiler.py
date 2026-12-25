#!/usr/bin/env python3
"""Every Rust program that a release ships was built with the Rust that its own part pins (third-party-compiler.py, which compares).

Looks at each file of the runtime zip, and at kilnctl and kiln. A file made by rustc holds the compiler's commit; its part follows from
what it is: Enshwick's DLL is the part enshwick, every other Windows file the part windows, every Linux one the part linux. The files
in ALWAYS must be there and hold a commit, so a Rust DLL that lost it, or that a release forgot, is red and not skipped."""
import os
import pathlib
import re
import subprocess
import sys
import zipfile

COMMIT = re.compile(rb"rustc[/\\][0-9a-f]{40}")
ENSHWICK = "runtime/kiln/plugins/enshwick/enshwick.dll"
ALWAYS = [ENSHWICK, "runtime/kiln/plugins/kiln-eml.dll", "runtime/kiln/plugins/kiln-sfi.dll", "runtime/kiln/plugins/kiln-shroudlink.dll",
          "runtime/kiln/plugins/shroudforge/shroudforge-runtime.dll", "runtime/kiln/tools/eml-inspect/linux-x86_64/kiln-eml-inspect",
          "runtime/kiln/tools/eml-inspect/windows-x86_64/kiln-eml-inspect.exe"]
PROGRAMS = ["runtime/kilnctl", "runtime/kilnctl.exe", "sdk/kiln", "sdk/kiln.exe"]


def part(name, data):
    if name == ENSHWICK:
        return "enshwick"
    return "windows" if data[:2] == b"MZ" else "linux"


def main():
    release, base = pathlib.Path(os.environ["PIPE_IN"], "release"), pathlib.Path(os.environ["TMPDIR"], "rust")
    zips = sorted(release.glob("runtime/kiln-runtime-*.zip"))
    if len(zips) != 1:
        sys.exit(f"runtime/ must hold exactly one kiln-runtime-*.zip; it holds {len(zips)}")
    words = {}

    def take(name, data):
        to = base / name
        to.parent.mkdir(parents=True, exist_ok=True)
        to.write_bytes(data)
        words[name] = f"{part(name, data)}={name}"

    with zipfile.ZipFile(zips[0]) as z:
        for i in z.infolist():
            data = z.read(i)
            if "runtime/" + i.filename in ALWAYS or COMMIT.search(data):
                take("runtime/" + i.filename, data)
    for name in PROGRAMS:
        take(name, (release / name).read_bytes())
    for name in ALWAYS:  # one that is not in the zip: the comparison says so
        words.setdefault(name, f"{'enshwick' if name == ENSHWICK else 'linux' if 'linux' in name else 'windows'}={name}")
    return subprocess.run([sys.executable, pathlib.Path(__file__).with_name("third-party-compiler.py"), *(words[n] for n in sorted(words))],
                          env={**os.environ, "PIPE_DEP": str(base)}).returncode


if __name__ == "__main__":
    sys.exit(main())

#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Builds many managed projects as one solution, then lays their files out as one `dotnet build -o` per project would.

    KILN_OUT=<build dir> python3 -I tools/package/one_solution.py <name> [-p:X=Y ...] --to <folder> <project>... [--to ...]

One `dotnet build` of a generated solution compiles each project once and side by side; a call per project starts MSBuild
and the compiler anew each time and builds one after another. Used by tools/package/stage.sh, tools/deploy-server.sh and
managed/Kiln.Sdk/pack.sh (tools/typegen/build-game.sh does the same for the variants of Kiln.Game).

A solution cannot be built with -o, so each project's own output folder ($KILN_OUT/dotnet/bin/<project>/release) is
copied into its --to folder. As with -o, the projects it references go there too: the list is NuGet's, from the
project.assets.json the build restored. The -p: options go to every project.

Exit codes:
  0  built and copied
  1  the build failed, or a project left no DLL: the errors and the log's name are on stderr, nothing was copied
  2  wrong usage
  3  switched off with KILN_ONE_SOLUTION=0 (says nothing)
On 1 and 3 the callers build each project alone, so a failure still names its project and its log.
Files: $KILN_OUT/one-solution/<name>.slnx and <name>.log.
"""
import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path
from xml.sax.saxutils import quoteattr


class Failed(Exception):
    pass


def parse(argv):
    """(name, [-p: options], [(folder, [projects])])"""
    if not argv or argv[0].startswith("-"):
        raise ValueError("the first argument is the build's name")
    name, props, groups = argv[0], [], []
    rest = iter(argv[1:])
    for a in rest:
        if a.startswith("-p:"):
            props.append(a)
        elif a == "--to":
            folder = next(rest, None)
            if folder is None:
                raise ValueError("--to needs a folder")
            groups.append((Path(folder), []))
        elif a.startswith("-"):
            raise ValueError(f"unknown option {a}")
        elif not groups:
            raise ValueError(f"{a} comes before any --to <folder>")
        elif not Path(a).is_file():
            raise ValueError(f"no such project: {a}")
        else:
            groups[-1][1].append(Path(a).resolve())
    if not groups or not all(projects for _, projects in groups):
        raise ValueError("every --to <folder> needs at least one project")
    return name, props, groups


def error_lines(log):
    """The log's distinct error lines without the [project] suffix, else its end."""
    lines = log.read_text(encoding="utf-8", errors="replace").splitlines()
    errors = sorted({re.sub(r" \[[^\]]*\]$", "", line.strip()) for line in lines
                     if re.search(r"(^|: )(fatal )?error\b", line)})
    return errors[:20] or lines[-25:]


def with_references(artifacts, project):
    """The project's name and the names of all projects it references, directly or not."""
    assets = artifacts / "obj" / project.stem / "project.assets.json"
    try:
        libraries = json.loads(assets.read_text(encoding="utf-8"))["libraries"]
    except (OSError, ValueError, KeyError) as e:
        raise Failed(f"cannot read which projects {project.stem} references from {assets}: {e!r}")
    return [project.stem] + sorted(Path(lib["msbuildProject"].replace("\\", "/")).stem
                                   for lib in libraries.values() if lib.get("type") == "project")


def build(work, artifacts, name, props, groups):
    slnx, log = work / f"{name}.slnx", work / f"{name}.log"
    projects = dict.fromkeys(p for _, group in groups for p in group)
    slnx.write_text("<Solution>\n" + "".join(f"  <Project Path={quoteattr(str(p))} />\n" for p in projects)
                    + "</Solution>\n", encoding="utf-8")
    # ShouldUnsetParentConfigurationAndPlatform=false: a referenced project that is not in the solution builds in Release
    # too, not in its default Debug (as in tools/check.sh). No node reuse: no build process outlives this call.
    command = ["dotnet", "build", str(slnx), "-c", "Release", "--artifacts-path", str(artifacts), "-v", "q", "-nologo",
               "-m", "-nodeReuse:false", "-p:ShouldUnsetParentConfigurationAndPlatform=false", *props]
    with open(log, "wb") as f:
        rc = subprocess.run(command, stdin=subprocess.DEVNULL, stdout=f, stderr=subprocess.STDOUT).returncode
    if rc:
        raise Failed("\n".join([*error_lines(log), f"the build of {len(projects)} projects failed (exit {rc}, log: {log})"]))
    return len(projects)


def copy(artifacts, groups):
    # every folder is looked up before the first file is copied: a failure leaves the --to folders as they were
    plan = []
    for folder, projects in groups:
        for name in dict.fromkeys(n for p in projects for n in with_references(artifacts, p)):
            made = artifacts / "bin" / name / "release"
            if not (made / f"{name}.dll").is_file():
                raise Failed(f"no {made / name}.dll after the build")
            plan.append((made, folder))
    for made, folder in plan:
        shutil.copytree(made, folder, dirs_exist_ok=True)


def main(argv):
    if os.environ.get("KILN_ONE_SOLUTION") == "0":
        return 3
    try:
        name, props, groups = parse(argv)
        out = Path(os.environ["KILN_OUT"]).resolve()
    except KeyError:
        print("one-solution: KILN_OUT is not set", file=sys.stderr)
        return 2
    except ValueError as e:
        print(f"one-solution: {e}\nusage: one_solution.py <name> [-p:X=Y ...] --to <folder> <project>... [--to ...]", file=sys.stderr)
        return 2
    work, artifacts = out / "one-solution", out / "dotnet"
    try:
        work.mkdir(parents=True, exist_ok=True)
        count = build(work, artifacts, name, props, groups)
        copy(artifacts, groups)
    except (Failed, OSError) as e:
        print(f"{e}\none-solution: {name}: failed (above)", file=sys.stderr)
        return 1
    print(f"one-solution: {name}: {count} projects")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))

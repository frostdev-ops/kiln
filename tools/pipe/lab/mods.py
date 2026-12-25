# SPDX-License-Identifier: MIT
"""Lab mods as parts: each one built once for the sources it was made from, all that a run names in one build."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

from .parts import NAME, canonical
from .play import Broken, Machine
from .scenario import _short

BUILD_S = 900
SHARED = ("managed/", "Directory.", "NuGet.config", "nuget.config", "global.json", "VERSION")  # what every mod is built against
NOT_SHARED = ("managed/tests/",)


class Mods:
    def __init__(self, repo, parts, files, say=lambda text: None):
        """files: path -> (mode, git blob) of the repository as it lies there, new and changed files too (keys.Tree)."""
        self.repo, self.parts, self.files, self.say = Path(repo), parts, files, say

    def key(self, folder):
        """The hash of all that decides how the mod comes out."""
        folder = Path(folder).resolve()
        if folder.is_relative_to(self.repo.resolve()):
            at = folder.relative_to(self.repo.resolve()).as_posix() + "/"
            own = [[p[len(at):], *f] for p, f in self.files.items() if p.startswith(at)]
        else:  # a private mod beside the repository
            own = [[p.relative_to(folder).as_posix(), hashlib.sha256(p.read_bytes()).hexdigest()] for p in folder.rglob("*")
                   if p.is_file() and not {"bin", "obj"} & set(p.relative_to(folder).parts)]
        shared = [[p, *f] for p, f in self.files.items() if p.startswith(SHARED) and not p.startswith(NOT_SHARED)] if list(folder.glob("*.csproj")) else []
        return hashlib.sha256(canonical([sorted(own), sorted(shared)])).hexdigest()[:24]

    def get(self, wanted):
        """{mod id: its Part}. wanted: {mod id: its folder}. What is missing is built, all in one go."""
        names = {m: f"{m}@{self.key(f)}" for m, f in wanted.items()}
        for m, n in names.items():
            if not NAME.fullmatch(n):
                raise Broken(f"the mod id {m!r} cannot name a part")
        with self.parts.lock("labmods", "build"):  # a second runner on this machine waits, and then finds them
            out = {m: self.parts.get("labmods", n) for m, n in names.items()}
            missing = {m: Path(wanted[m]) for m, p in out.items() if p is None}
            if missing:
                out.update(self.make(missing, names))
        return out

    def make(self, missing, names):
        out = {}
        with tempfile.TemporaryDirectory(prefix="lab-mods-", dir=self._room()) as tmp:
            projects = {m: p for m, f in missing.items() if (p := next(iter(sorted(f.glob("*.csproj"))), None))}
            if projects:
                self.build(projects, Path(tmp))
            for m, folder in missing.items():
                to = Path(tmp) / "out" / m
                if m in projects:
                    made = Path(tmp) / "artifacts/bin" / projects[m].stem / "release"
                    if not made.is_dir():
                        raise Broken(f"the build of {m} left nothing in {made.relative_to(tmp)}")
                    shutil.copytree(made, to, ignore=shutil.ignore_patterns("*.pdb", "*.deps.json"))
                else:
                    shutil.copytree(folder, to)
                shutil.copyfile(folder / "kiln.mod.json", to / "kiln.mod.json")
                out[m] = self.parts.add("labmods", names[m], to, facts=dict(id=m), take=True)
        return out

    def _room(self):
        room = self.parts.root / ".tmp"
        room.mkdir(parents=True, exist_ok=True)
        return room

    def build(self, projects, tmp):
        """One build of all of them: the projects they share are compiled once."""
        dotnet = shutil.which("dotnet")
        if not dotnet:
            raise Machine(f"there is no dotnet on this machine, and {len(projects)} lab mods are not built yet: {', '.join(projects)}")
        clash = {p.stem for p in projects.values() if sum(q.stem == p.stem for q in projects.values()) > 1}
        if clash:
            raise Broken(f"two lab mods have a project called {clash.pop()}.csproj: their projects need names of their own")
        solution = tmp / "labs.slnx"
        solution.write_text("<Solution>\n" + "".join(f'  <Project Path="{p}" />\n' for p in projects.values()) + "</Solution>\n", encoding="utf-8")
        cores = int(float(os.environ.get("PIPE_CORES") or min(8, os.cpu_count() or 1)))
        cmd = [dotnet, "build", str(solution), "-c", "Release", f"-m:{cores}", "-nodeReuse:false", "-p:UseSharedCompilation=false", "--artifacts-path",
               str(tmp / "artifacts"), "-v", "q", "-nologo"]
        self.say(f"builds {len(projects)} lab mods: {', '.join(projects)}")
        try:
            r = subprocess.run(cmd, cwd=self.repo, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace",
                               timeout=BUILD_S, env={**os.environ, "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "MSBUILDTERMINALLOGGER": "off"})
        except subprocess.TimeoutExpired:
            raise Machine(f"the build of the lab mods took longer than {BUILD_S} s") from None
        if r.returncode:
            raise BuildFailed(self.errors(r.stdout), r.stdout)

    def errors(self, text):
        """[(file, line, message)] of the compiler's errors, each once."""
        found = dict.fromkeys(re.findall(r"^\s*(.+?)\((\d+),\d+\): error (\w+: .+?)(?: \[[^\]]*\])?$", text, re.M))
        return [(_short(f, self.repo), int(n), m) for f, n, m in found]


class BuildFailed(Broken):
    """A lab mod does not compile. found: [(file, line, message)]."""

    def __init__(self, found, output):
        self.found, self.output = found, output
        what = "; ".join(f"{f}:{n}: {m}" for f, n, m in found[:3]) or json.dumps(output.strip()[-400:])
        super().__init__(f"the lab mods do not compile: {what}" + (f"; {len(found) - 3} more errors" if len(found) > 3 else ""))

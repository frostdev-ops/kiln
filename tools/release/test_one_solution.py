#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The managed projects built as one solution (tools/package/one_solution.py) and what its callers do when that fails.

Most cases run with a stand-in for dotnet that writes text files, in a scratch tree; Real builds four tiny projects with
the real SDK, once with a `dotnet build -o` each and once as one solution, and compares the folders (skipped without dotnet):
    python3 -I tools/release/test_one_solution.py
"""
import fcntl
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
TOOL = REPO / "tools/package/one_solution.py"

# dotnet build <project|.slnx> [-o DIR] ...: fails for the projects named in STUB_BROKEN, else writes <name>.dll into the
# project's artifacts folder, or into -o; STUB_NO_DLL names one that "succeeds" without its DLL, STUB_KILLED=1 ends the
# solution build as a killed compiler does. Logs each call.
DOTNET = r'''#!/usr/bin/env python3
import json, os, re, sys
from pathlib import Path
args = sys.argv[1:]
with open(os.environ["STUB_LOG"], "a") as f:
    f.write(json.dumps(args) + "\n")
target = Path(args[1])
out = Path(args[args.index("-o") + 1]) if "-o" in args else None
artifacts = Path(args[args.index("--artifacts-path") + 1])
projects = [Path(p) for p in re.findall(r'Path="([^"]*)"', target.read_text())] if target.suffix == ".slnx" else [target]
if target.suffix == ".slnx" and os.environ.get("STUB_KILLED"):
    print('/sdk/Csc.targets(1,1): error MSB6006: "csc" exited with code 137. [/src/A/A.csproj]')
    sys.exit(1)
bad = [p.stem for p in projects if p.stem in os.environ.get("STUB_BROKEN", "").split()]
for n in bad:
    print(f"/src/{n}/Code.cs(1,1): error CS1002: ; expected in {n} [/src/{n}/{n}.csproj]")
if bad:
    sys.exit(1)
def put(p, text):
    p.parent.mkdir(parents=True, exist_ok=True)
    p.write_text(text)
for p in projects:
    refs = re.findall(r'Include="([^"]*)"', p.read_text())
    put(artifacts / "obj" / p.stem / "project.assets.json", json.dumps({"libraries": {
        **{f"{Path(r).stem}/1.0.0": {"type": "project", "msbuildProject": r} for r in refs},
        "Some.Package/1.0.0": {"type": "package"}}}))
    for n in [p.stem, *(Path(r).stem for r in refs)]:
        if n != os.environ.get("STUB_NO_DLL"):
            put((out or artifacts / "bin" / n / "release") / f"{n}.dll", n)
'''


def put(path, text, mode=0o644):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")
    path.chmod(mode)


def tree(folder):
    return sorted(str(p.relative_to(folder)) for p in folder.rglob("*") if p.is_file())


class Case(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="kiln-one-solution-")
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name).resolve()
        self.repo, self.out, self.log = self.root / "repo", self.root / "out", self.root / "calls"
        put(self.root / "bin/dotnet", DOTNET, 0o755)
        self.project("managed/Kiln.Api/Kiln.Api")
        self.project("managed/Kiln.Host/Kiln.Host", "../Kiln.Api/Kiln.Api.csproj")
        self.project("managed/Kiln.Game/Kiln.Game")
        for name in ("Kiln.Eml", "Kiln.One", "Kiln.Two"):
            self.project(f"managed/services/{name}/{name}")
        self.project("mods/samples/Hello/Hello", "../../../managed/Kiln.Api/Kiln.Api.csproj")
        self.project("mods/Kiln.Admin/Kiln.Admin")

    def project(self, path, *refs):
        put(self.repo / f"{path}.csproj", "<Project>" + "".join(f'<ProjectReference Include="{r}" />' for r in refs) + "</Project>")

    def env(self, **more):
        env = {k: v for k, v in os.environ.items() if k not in ("KILN_ONE_SOLUTION", "KILN_RELEASE_BUILD")}
        return {**env, "PATH": f"{self.root / 'bin'}{os.pathsep}{os.environ['PATH']}", "KILN_OUT": str(self.out),
                "STUB_LOG": str(self.log), **more}

    def calls(self):
        return [json.loads(line) for line in self.log.read_text().splitlines()] if self.log.exists() else []


class Tool(Case):
    def run_tool(self, *args, **env):
        return subprocess.run([sys.executable, "-I", str(TOOL), *map(str, args)], env=self.env(**env),
                              capture_output=True, text=True)

    def two_groups(self, **env):
        return self.run_tool("t", "-p:X=a%3Bb", "--to", self.out / "host", self.repo / "managed/Kiln.Host/Kiln.Host.csproj",
                             self.repo / "managed/services/Kiln.One/Kiln.One.csproj",
                             "--to", self.out / "mods/hello", self.repo / "mods/samples/Hello/Hello.csproj", **env)

    def test_one_call_and_each_folder_gets_its_projects_and_what_they_reference(self):
        r = self.two_groups()
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertEqual(tree(self.out / "host"), ["Kiln.Api.dll", "Kiln.Host.dll", "Kiln.One.dll"])
        self.assertEqual(tree(self.out / "mods/hello"), ["Hello.dll", "Kiln.Api.dll"])
        self.assertEqual(len(self.calls()), 1)
        self.assertIn("-p:X=a%3Bb", self.calls()[0])
        self.assertNotIn("-o", self.calls()[0])

    def test_a_failed_build_names_the_error_and_the_log_and_copies_nothing(self):
        r = self.two_groups(STUB_BROKEN="Kiln.One")
        self.assertEqual(r.returncode, 1)
        self.assertIn("error CS1002: ; expected in Kiln.One\n", r.stderr)
        self.assertIn(str(self.out / "one-solution/t.log"), r.stderr)
        self.assertFalse((self.out / "host").exists())

    def test_a_project_without_its_dll_is_a_failure_and_copies_nothing(self):
        put(self.out / "dotnet/bin/Hello/release/Hello.dll", "of an earlier build")
        r = self.two_groups(STUB_NO_DLL="Hello")
        self.assertEqual(r.returncode, 1)
        self.assertIn("Hello.dll after the build", r.stderr)
        self.assertFalse((self.out / "host").exists())

    def test_nothing_of_an_earlier_build_is_left_in_the_folders(self):
        put(self.out / "host/Kiln.Gone.dll", "a service that is no longer there")
        put(self.out / "dotnet/bin/Kiln.One/release/Kiln.One.xml", "no longer written")
        r = self.two_groups()
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertEqual(tree(self.out / "host"), ["Kiln.Api.dll", "Kiln.Host.dll", "Kiln.One.dll"])

    def test_a_killed_compiler_leaves_no_build_files_a_failed_compile_does(self):
        made = self.out / "dotnet/obj/Kiln.One/release/Kiln.One.dll"
        put(made, "half a fi")
        r = self.two_groups(STUB_BROKEN="Kiln.One")
        self.assertEqual((r.returncode, made.exists()), (1, True), r.stderr)
        r = self.two_groups(STUB_KILLED="1")
        self.assertEqual((r.returncode, made.exists()), (1, False), r.stderr)
        self.assertIn("a build process was killed", r.stderr)

    def test_a_second_run_in_the_same_folder_waits(self):
        (self.out / "one-solution").mkdir(parents=True)
        with open(self.out / "one-solution/lock", "w") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            p = subprocess.Popen([sys.executable, "-I", str(TOOL), "t", "--to", str(self.out / "host"),
                                  str(self.repo / "managed/Kiln.Game/Kiln.Game.csproj")], env=self.env(),
                                 stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True)
            self.assertIn("waiting for another build", p.stderr.readline())
            self.assertEqual(self.calls(), [])
        p.communicate(timeout=60)
        self.assertEqual((p.returncode, tree(self.out / "host")), (0, ["Kiln.Game.dll"]))

    def test_a_path_through_a_symlink_stays_as_it_is_given(self):
        self.out.mkdir()
        (self.root / "link").symlink_to(self.out)
        (self.root / "src").symlink_to(self.repo)
        r = self.run_tool("t", "--to", self.root / "link/host", self.root / "src/managed/Kiln.Game/Kiln.Game.csproj",
                          KILN_OUT=str(self.root / "link"))
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertIn(str(self.root / "link/dotnet"), self.calls()[0])
        self.assertIn(f'"{self.root}/src/managed/', (self.out / "one-solution/t.slnx").read_text())

    def test_switched_off_it_does_nothing_and_says_nothing(self):
        r = self.two_groups(KILN_ONE_SOLUTION="0")
        self.assertEqual((r.returncode, r.stdout, r.stderr, self.calls()), (3, "", "", []))

    def test_wrong_usage(self):
        project = self.repo / "managed/Kiln.Api/Kiln.Api.csproj"
        for args, says in (((), "name"), (("t",), "--to"), (("t", project), "before any --to"), (("t", "--to", "x"), "at least one"),
                           (("t", "--to", "x", self.repo / "no.csproj"), "no such project"), (("t", "-q"), "unknown option")):
            r = self.run_tool(*args)
            self.assertEqual(r.returncode, 2, args)
            self.assertIn(says, r.stderr)
        # a --to folder is emptied, so it has to be one inside the build folder
        for folder in (self.repo, self.out, self.out / "dotnet"):
            r = self.run_tool("t", "--to", folder, project)
            self.assertEqual(r.returncode, 2, folder)
            self.assertIn("under KILN_OUT", r.stderr)
        self.assertTrue(project.is_file())
        r = self.run_tool("t", "--to", self.out / "host", project, KILN_OUT="")
        self.assertEqual(r.returncode, 2)
        self.assertIn("KILN_OUT is not set", r.stderr)
        self.assertEqual(self.calls(), [])


class Callers(Case):
    """The managed part of stage.sh and deploy-server.sh, cut out of the scripts and run on the scratch tree."""

    def block(self, script, start, prelude, **env):
        text = (REPO / script).read_text(encoding="utf-8")
        begin = text.index(start)
        block = text[begin:text.index("  # one Kiln.Game per verified game build", begin)]
        put(self.repo / "tools/package/one_solution.py", TOOL.read_text(encoding="utf-8"))
        put(self.root / "block.sh", f'set -euo pipefail\nrepo={self.repo} out={self.out}\n{prelude}\n{block}\necho went on\n')
        return subprocess.run(["bash", str(self.root / "block.sh")], env=self.env(**env), capture_output=True, text=True)

    def stage(self, allow_missing=0, **env):
        text = (REPO / "tools/package/stage.sh").read_text(encoding="utf-8")
        helpers = text[text.index("# a required part is missing: stop"):text.index('"$repo/tools/package/fetch-dotnet.sh" >/dev/null')]
        prelude = ('warn() { echo "stage: WARNING: $*" >&2; }\ndie() { echo "stage: $*" >&2; exit 1; }\n'
                   f"allow_missing={allow_missing}\n{helpers}")
        return self.block("tools/package/stage.sh", "  # The managed parts:", prelude, **env)

    def deploy(self, **env):
        return self.block("tools/deploy-server.sh", "  # The managed parts:", 'warn() { echo "deploy: WARNING: $*" >&2; }', **env)

    def test_both_ways_give_the_same_folders(self):
        for run in (self.stage, self.deploy):
            trees = []
            for switch in ("1", "0"):
                shutil.rmtree(self.out, ignore_errors=True)
                self.log.unlink(missing_ok=True)
                r = run(KILN_ONE_SOLUTION=switch)
                self.assertEqual(r.returncode, 0, r.stderr)
                trees.append((tree(self.out / "host"), tree(self.out / "mods")))
                self.assertEqual(len(self.calls()) == 1, switch == "1", self.calls())
            self.assertEqual(trees[0], trees[1])
            self.assertIn("Kiln.Two.dll", trees[0][0])

    def test_stage_names_a_failed_service_and_its_log_and_stops(self):
        r = self.stage(STUB_BROKEN="Kiln.One")
        self.assertEqual(r.returncode, 1)
        self.assertIn(f"stage: managed service Kiln.One failed to build (log: {self.out}/stage-logs/Kiln.One.log)", r.stderr)
        self.assertNotIn("went on", r.stdout)

    def test_stage_allow_missing_leaves_only_the_failed_one_out(self):
        r = self.stage(allow_missing=1, STUB_BROKEN="Kiln.One")
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertIn("managed service Kiln.One failed to build", r.stderr)
        self.assertEqual(tree(self.out / "host"), ["Kiln.Api.dll", "Kiln.Eml.dll", "Kiln.Game.dll", "Kiln.Host.dll", "Kiln.Two.dll"])
        self.assertTrue((self.out / "mods/kiln-admin/Kiln.Admin.dll").is_file())

    def test_stage_says_that_the_variants_were_built_one_by_one(self):
        # the line stage.sh greps for in build-game.sh's log, which nobody reads after a green build
        text = (REPO / "tools/package/stage.sh").read_text(encoding="utf-8")
        said = re.search(r"grep '\^(build-game: [^']*)' \"\$logs/build-game\.log\" >&2", text).group(1)
        self.assertIn(f'echo "{said}', (REPO / "tools/typegen/build-game.sh").read_text(encoding="utf-8"))

    def test_deploy_skips_a_failed_service_with_a_warning(self):
        r = self.deploy(STUB_BROKEN="Kiln.One")
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertIn("deploy: WARNING: managed service Kiln.One failed to build; skipped", r.stderr)
        self.assertEqual(tree(self.out / "host"), ["Kiln.Api.dll", "Kiln.Eml.dll", "Kiln.Game.dll", "Kiln.Host.dll", "Kiln.Two.dll"])
        self.assertTrue((self.out / "mods/hello/Hello.dll").is_file())

    def test_deploy_stops_without_kiln_eml_or_kiln_game(self):
        for name, says in (("Kiln.Eml", "deploy: Kiln.Eml build failed"), ("Kiln.Game", "deploy: Kiln.Game failed to build (log: ")):
            r = self.deploy(STUB_BROKEN=name)
            self.assertEqual(r.returncode, 1, r.stderr)
            self.assertIn(says, r.stderr)
            self.assertNotIn("went on", r.stdout)


@unittest.skipUnless(shutil.which("dotnet"), "no dotnet here")
class Real(unittest.TestCase):
    """The real SDK: a base, a library over it, a host that copies its references, and a mod that does not."""

    def test_same_files_and_same_assemblies_as_a_build_each(self):
        tmp = tempfile.TemporaryDirectory(prefix="kiln-one-solution-real-")
        self.addCleanup(tmp.cleanup)
        root = Path(tmp.name).resolve() / "a folder & more"
        src = root / "src"
        put(src / "Directory.Build.props", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework>"
            "<Deterministic>true</Deterministic></PropertyGroup></Project>")
        put(src / "Directory.Build.targets", "<Project />")

        def project(name, refs="", props=""):
            put(src / name / f"{name}.csproj", f'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>{props}</PropertyGroup>'
                f"<ItemGroup>{refs}</ItemGroup></Project>")
            return src / name / f"{name}.csproj"

        def ref(name, more=' Private="false"'):
            return f'<ProjectReference Include="../{name}/{name}.csproj"{more} />'
        project("Base", props="<GenerateDocumentationFile>true</GenerateDocumentationFile>")
        put(src / "Base/B.cs", "/// <summary>b</summary>\npublic class B { }")
        lib = project("Lib", ref("Base"))
        put(src / "Lib/L.cs", "public class L : B { }")
        host = project("Host", ref("Base", ""), "<EnableDynamicLoading>true</EnableDynamicLoading>")
        put(src / "Host/H.cs", "public class H : B { }")
        mod = project("Mod", ref("Lib", ' Private="false" ExcludeAssets="runtime"')
                      + '<None Include="mod.json" CopyToOutputDirectory="PreserveNewest" />')
        put(src / "Mod/M.cs", "public class M { }")
        put(src / "Mod/mod.json", "{}")
        env = {**os.environ, "MSBUILDDISABLENODEREUSE": "1", "UseSharedCompilation": "false", "DOTNET_CLI_TELEMETRY_OPTOUT": "1"}
        env.pop("KILN_ONE_SOLUTION", None)
        # the same build folder both times, as its path is part of what the compiler writes
        out, trees = root / "out", {}
        for way in ("each", "one"):
            shutil.rmtree(out, ignore_errors=True)
            if way == "each":
                for p, to in ((host, "host"), (lib, "host"), (mod, "mod")):
                    r = subprocess.run(["dotnet", "build", str(p), "-c", "Release", "-o", str(out / to), "--artifacts-path",
                                        str(out / "dotnet"), "-v", "q", "-nologo"], env=env, capture_output=True, text=True)
                    self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            else:
                # first with documentation for all, as the SDK is built: nothing of it may stay for the second build
                for more in (["-p:GenerateDocumentationFile=true"], []):
                    r = subprocess.run([sys.executable, "-I", str(TOOL), "t", *more, "--to", str(out / "host"), str(host),
                                        str(lib), "--to", str(out / "mod"), str(mod)], env={**env, "KILN_OUT": str(out)},
                                       capture_output=True, text=True)
                    self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
                    self.assertEqual((out / "host/Host.xml").exists(), bool(more))
            trees[way] = {f"{to}/{n}": (out / to / n).read_bytes() for to in ("host", "mod") for n in tree(out / to)}
        self.assertEqual(sorted(trees["one"]), sorted(trees["each"]))
        for wanted in ("host/Base.dll", "host/Base.xml", "host/Host.runtimeconfig.json", "host/Lib.deps.json", "mod/mod.json"):
            self.assertIn(wanted, trees["one"])
        self.assertEqual([n for n in trees["one"] if trees["one"][n] != trees["each"][n]], [])


if __name__ == "__main__":
    unittest.main()

# SPDX-License-Identifier: MIT
"""The managed build and its tests (pipeline/run/managed-check.sh, dotnet-test.sh) with a made-up dotnet: what is laid out, what is
counted, and every way a test program can end that must not look green."""
import hashlib
import json
import os
import subprocess
import sys
import textwrap
import unittest

from tests.made_up import PIPE, MadeUp

KILN = os.path.dirname(os.path.dirname(PIPE))
SCRIPTS = ("pipeline/run/dotnet-env.sh", "pipeline/run/managed-check.sh", "pipeline/run/dotnet-test.sh", "pipeline/run/dotnet_test.py",
           "pipeline/run/unpack.py", "tools/pipe/shards.py", "tools/pipe/formats.py")

# `dotnet restore` and `build` make bin/<project>/release for every project of the solution; `dotnet X.dll` is a test program whose
# tests stand in tests.json: {"Class.Method": what happens}
DOTNET = r'''#!/usr/bin/env python3
import json, os, re, signal, sys, time
a = sys.argv[1:]
if a[0] == "build-server": sys.exit()
if a[0] in ("restore", "build"):
    art = a[a.index("--artifacts-path") + 1]
    packages = os.environ["NUGET_PACKAGES"]
    if a[0] == "restore":
        os.makedirs(packages, exist_ok=True)
        places = open(os.environ["HOME"] + "/.nuget/NuGet/NuGet.Config").read()
        if os.listdir(re.search('key="fetched" value="([^"]*)"', places)[1]) != ["x.1.0.0.nupkg"]: sys.exit("error NU1101: Unable to find package x")
        try: os.mkdir(packages + "/unpacking")
        except FileExistsError: sys.exit("NuGet.targets(198,5): error : Could not find file '" + packages + "/x.cet'")
        time.sleep(0.3)
        os.rmdir(packages + "/unpacking")
        sys.exit()
    for path in re.findall('Path="([^"]*)"', open(a[1]).read()):
        name = os.path.basename(path)[:-7]
        to = f"{art}/bin/{name}/release"
        os.makedirs(to)
        for x in ("dll", "xml", "pdb"): open(f"{to}/{name}.{x}", "w").write(name + x)
        open(f"{to}/Other.dll", "w").write("a copy")
        open(f"{to}/.msCoverageSourceRootsMapping_{name}", "w").write(art)
        if "Tests" in name: open(f"{to}/mods.txt", "w").write(f"{art}/bin/Mod/release/Mod.dll\n")
        if os.environ.get("KILN_GIT") != "0000000": sys.exit("no fixed stamp")
        if name == "Kiln.Host":
            os.mkdir(to + "/data")
            for x in ("", "data/"): open(f"{to}/{x}kiln.mod.json", "w").write('{\n  "built": "%d",\n  "id": "x"\n}\n' % time.time_ns())
        if os.path.exists(os.path.dirname(path) + "/leaks"): open(f"{to}/{name}.dll", "w", encoding="utf-16-le").write("x" + path)
    sys.exit()

tests = json.load(open("tests.json"))
def options(name): return [a[i + 1] for i, x in enumerate(a) if x == name]
if "-list" in a:
    print("xunit says hello")
    print(json.dumps([{"Class": t.rpartition(".")[0], "Method": t.rpartition(".")[2]} for t in tests]))
    sys.exit()
def say(kind, **more): print(json.dumps({"$type": kind, **more}), flush=True)
wanted = [t for t in tests if t not in options("-method-") and (not options("-method") or t in options("-method"))
          and (not options("-class") or t.rpartition(".")[0] in options("-class"))]
failed = skipped = 0
say("discovery-complete", TestCasesToRun=len(wanted))
for t in wanted:
    cls, _, name = t.rpartition(".")
    what, ids = tests[t], {"TestCaseUniqueID": "c" + t, "TestUniqueID": "t" + t}
    say("test-case-starting", **ids, TestCaseDisplayName=t, TestClassName=cls, TestMethodName=name, SourceFilePath=f"../../../src/managed/tests/X.Tests/{cls}.cs", SourceLineNumber=7)
    say("test-starting", **ids, TestDisplayName=t + "(1)")
    if what == "noise": print("half a line", end="", flush=True)
    if what == "red":
        failed += 1
        say("test-failed", **ids, ExceptionTypes=["X"], Messages=["wrong: 1 is not 2"], Output="said", StackTraces=[
            f"   at Helper() in ../../../src/managed/tests/X.Tests/Helper.cs:line 3\n   at {t}() in ../../../src/managed/tests/X.Tests/{cls}.cs:line 9"])
    if what == "skip":
        skipped += 1
        say("test-skipped", **ids, Reason="no client")
    if what == "crash":
        print(f"Fatal error. System.AccessViolationException\n   at Some.Other.Thing()\n   at {t}()", file=sys.stderr, flush=True)
        os.kill(os.getpid(), signal.SIGSEGV)
    if what == "silent crash": os.kill(os.getpid(), signal.SIGABRT)
    if what == "exit": sys.exit(0)
    if what == "writes": open("tests.json", "a").write("\n"); open("../../../src/managed/tests/X.Tests/A.cs").read()
    if what == "forgets": continue
    say("test-case-finished", **ids, ExecutionTime=1.25)
if "cleanup" in tests.values(): say("test-class-cleanup-failure", Messages=["not cleaned"], ExceptionTypes=["Y"], StackTraces=[""])
say("test-assembly-finished", TestsTotal=len(wanted), TestsFailed=failed, TestsSkipped=skipped, TestsNotRun=0)
sys.exit(1 if failed or "bad exit" in tests.values() else 0)
'''


class Managed(MadeUp):
    def setUp(self):
        super().setUp()
        for p in SCRIPTS:
            with open(f"{KILN}/{p}", encoding="utf-8") as f:
                self.write(p, f.read(), mode=0o755 if p.endswith(".sh") or p.endswith("shards.py") else 0o644)
        os.makedirs(f"{self.home}/tools")
        with open(f"{self.home}/tools/dotnet", "w", encoding="utf-8") as f:
            f.write(DOTNET)
        os.chmod(f"{self.home}/tools/dotnet", 0o755)
        for p in ("managed/services/Lib/Lib.csproj", "managed/services/Lib/PublicAPI.Shipped.txt", "managed/Kiln.Host/Kiln.Host.csproj",
                  "managed/tests/X.Tests/X.Tests.csproj", "managed/tests/X.Tests/A.cs", "managed/Kiln.Analyzers/tests/Y.Tests/Y.Tests.csproj",
                  "managed/services/Kiln.DevTools/tests/Kiln.DevTools.Tests.csproj"):
            self.write(p, "x\n")
        self.commit()

    def env(self, **more):
        return super().env(**{"PATH": f"{self.home}/tools:{os.environ['PATH']}", **more})


class TheBuild(Managed):
    def steps_of(self, *names):
        self.steps("".join(textwrap.dedent(f'''
            [step.{n}]
            run = "pipeline/run/managed-check.sh"
            why = "all"
            kind = "build"
            src = ["managed/**", "pipeline/run/dotnet-env.sh", "pipeline/run/unpack.py"]
            deps = ["fetch-check-nuget"]
            out = ["bin/**"]
            ''') for n in names) + textwrap.dedent('''
            [step.fetch-check-nuget]
            run = "run/nuget.sh"
            why = "packages"
            kind = "build"
            out = ["nuget.tar"]
            ''') + f'[target.all]\nwhy = "all"\nsteps = {json.dumps(names)}\n')

    def setUp(self):
        super().setUp()
        self.write("run/nuget.sh", '#!/bin/sh -e\ncd "$TMPDIR"\necho x >x.1.0.0.nupkg\ntar -cf "$PIPE_OUT/nuget.tar" x.1.0.0.nupkg\n')

    def outputs(self, step):
        return {o["path"]: self.blob(o["sha256"]) for o in self.result(step)["outputs"]}

    def blob(self, sha):
        with open(f"{self.store}/blob/{sha[:2]}/{sha}", encoding="utf-8") as f:
            return f.read()

    def test_what_it_leaves(self):
        self.steps_of("managed-check")
        self.pipe("run", "all", want=0)
        got = self.outputs("managed-check")
        self.assertEqual({"Lib", "Kiln.Host", "X.Tests", "Y.Tests", "Kiln.DevTools.Tests"}, {p.split("/")[1] for p in got})
        self.assertEqual(["Lib.dll", "Lib.pdb", "Lib.xml"], sorted(p.split("/")[3] for p in got if "/Lib/" in p), "a library leaves its own files")
        self.assertIn("bin/Kiln.Host/release/Other.dll", got)
        self.assertEqual("@bin@/Mod/release/Mod.dll\n", got["bin/X.Tests/release/mods.txt"])

    def test_a_mod_does_not_say_when_it_was_built(self):
        self.steps_of("managed-check")
        self.pipe("run", "all", want=0)
        got = self.outputs("managed-check")
        self.assertEqual('{\n  "built": "2000-01-01T00:00:00Z",\n  "id": "x"\n}\n', got["bin/Kiln.Host/release/kiln.mod.json"])
        self.assertNotIn("2000-01-01", got["bin/Kiln.Host/release/data/kiln.mod.json"], "a file that a test reads stays as it is")

    def test_an_output_that_names_the_folder_of_the_build(self):
        self.write("managed/Kiln.Host/leaks", "x")
        self.steps_of("managed-check")
        self.pipe("run", "all", want=1)
        self.assertIn("these outputs name the folder they were built in:\nbin/Kiln.Host/release/Kiln.Host.dll\n", self.pipe("log", "managed-check").stdout)

    def test_a_record_without_a_project(self):
        self.write("managed/services/Two/PublicAPI.Shipped.txt", "x")
        self.steps_of("managed-check")
        self.pipe("run", "all", want=1)
        self.assertIn("managed/services/Two has a PublicAPI.Shipped.txt but not exactly one .csproj", self.pipe("log", "managed-check").stdout)

    def test_builds_side_by_side_do_not_share_a_packages_folder(self):
        names = [f"b{i}" for i in range(4)]
        self.steps_of(*names)
        self.pipe("run", "all", "--cores", "4", want=0)
        # the fault is there with one folder for all, or this test would prove nothing
        script = f"{self.repo}/pipeline/run/managed-check.sh"
        with open(script, encoding="utf-8") as f:
            text = f.read()
        own = "export NUGET_PACKAGES=$TMPDIR/packages\n"
        self.assertIn(own, text)
        self.write("pipeline/run/managed-check.sh", text.replace(own, f"export NUGET_PACKAGES={self.home}/packages\n"))
        self.assertIn("FAIL", self.pipe("run", "all", "--cores", "4").stdout)
        self.assertRegex("".join(self.pipe("log", n).stdout for n in names), r"Could not find file '.*/x\.cet'")

    def test_a_package_that_is_not_in_the_list(self):
        self.write("run/nuget.sh", '#!/bin/sh -e\ntar -cf "$PIPE_OUT/nuget.tar" -T /dev/null\n')
        self.steps_of("managed-check")
        self.pipe("run", "all", want=1)
        self.assertIn("pipeline/nuget-check.txt says how to add it", self.pipe("log", "managed-check").stdout)


class TheTests(Managed):
    def project(self, **tests):
        """X.Tests, built, with these tests: A__one="red" is the class A, the method one."""
        self.write("built/bin/X.Tests/release/tests.json", json.dumps({k.replace("__", "."): v for k, v in tests.items()}))
        self.write("built/bin/X.Tests/release/mods.txt", "@bin@/Mod/release/Mod.dll\n")
        self.write("built/bin/Mod/release/Mod.dll", "mod\n")
        self.write("run/built.sh", '#!/bin/sh -e\ncp -r built/bin "$PIPE_OUT/bin"\n')
        entry = textwrap.dedent('''
            run = "pipeline/run/dotnet-test.sh {name} {shard}"
            why = "unit tests"
            kind = "check"
            src = ["pipeline/run/*", "tools/pipe/*.py", "managed/tests/*/*"]
            deps = ["managed-check:bin/{name}/**", "managed-check:bin/Mod/**"]
            ''').replace(self.left_out, "")
        tests = 'discover = "managed/tests/*/*.csproj"' + entry
        self.steps('[step.managed-check]\nrun = "run/built.sh"\nwhy = "b"\nkind = "build"\nsrc = ["built/**"]\nout = ["bin/**"]\n'
                   f'[step.t]\n{tests}[step.s]\nsplit = "class"\nshards = 2\n{tests}' +
                   ('[step.timing]\nclass = "timing"\n' + tests.replace("csproj", "timing").replace("{shard}", "all timing") if self.timed else ""))

    timed = False
    left_out = "nothing"

    def run_it(self, want, step="t/X.Tests"):
        self.pipe("run", step, want=want)
        return self.result(step)

    def finding(self, r):
        self.assertTrue(r["findings"], r)
        f = r["findings"][0]
        return f.get("test"), f.get("file"), f.get("line"), f["message"]

    def test_counts(self):
        self.project(A__one="", A__two="noise", B__three="skip", B__four="writes")
        r = self.run_it(0)
        self.assertEqual({"run": 3, "skipped": 1, "why": {"no client": 1}, "units": {"A": [2, 2.5], "B": [2, 2.5]}}, r["tests"])
        log = self.pipe("log", "t/X.Tests").stdout
        self.assertIn("half a line", log)
        self.assertNotIn("$type", log)
        self.assertIn("X.Tests: 3 tests ran, 0 failed, 1 skipped", log)

    def test_a_red_test(self):
        self.project(A__one="", B__two="red")
        r = self.run_it(1)
        self.assertEqual(("B.two(1)", "managed/tests/X.Tests/B.cs", 9, "wrong: 1 is not 2"), self.finding(r))
        self.assertEqual(1, len(r["findings"]))
        self.assertIn("B.two(1)  managed/tests/X.Tests/B.cs:9  wrong: 1 is not 2", self.pipe("status").stdout)
        self.assertIn("output:\nsaid\n", self.pipe("log", "t/X.Tests").stdout)

    def test_a_crash_names_its_test_and_keeps_the_stack(self):
        self.project(A__one="", B__two="crash", C__three="")
        r = self.run_it(1)
        self.assertEqual(("B.two", "managed/tests/X.Tests/B.cs", 7, "the test program crashed in this test (signal 11 (Segmentation fault))"), self.finding(r))
        self.assertIn("at Some.Other.Thing()\n   at B.two()", self.pipe("log", "t/X.Tests").stdout)
        self.assertEqual((1, {"A": [1, 1.25]}), (r["tests"]["run"], r["tests"]["units"]))
        self.project(A__one="", B__two="silent crash")
        self.assertEqual("B.two", self.finding(self.run_it(1))[0])

    def test_ends_that_are_not_green(self):
        for tests, needle in (({"A__one": "", "B__two": "exit"}, "the test program crashed in this test (exit 0)"), ({}, "no test ran"),
                              ({"A__one": "bad exit"}, "the test program ended with exit 1, but no test failed"), ({"A__one": "cleanup"}, "not cleaned")):
            with self.subTest(needle):
                self.project(**tests)
                self.assertEqual(needle, self.finding(self.run_it(1))[3])

    def test_the_output_of_a_project_that_it_does_not_take(self):
        self.left_out = ', "managed-check:bin/Mod/**"'
        self.project(A__one="")
        self.assertEqual('X.Tests uses the output of Mod: add "managed-check:bin/Mod/**" to deps in the checks.toml beside its .csproj',
                         self.run_it(4)["findings"][0]["message"])

    def test_a_shard_that_only_skips(self):
        self.project(A__one="skip", B__two="")
        self.assertEqual((1, 1), tuple(self.run_it(0, "s/X.Tests")["tests"][k] for k in ("run", "skipped")))
        self.project(A__one="skip", B__two="skip")
        self.assertIn("ran no test in any shard (2 skipped)", self.run_it(2, "s/X.Tests")["findings"][0]["message"])
        self.assertIn("so it proves nothing", self.run_it(2)["findings"][0]["message"])

    def test_in_shards(self):
        self.project(A__one="", A__two="", B__three="skip", C__four="")
        r = self.run_it(0, "s/X.Tests")
        self.assertEqual((3, 1, {"A": [2, 2.5], "B": [1, 1.25], "C": [1, 1.25]}), (r["tests"]["run"], r["tests"]["skipped"], r["tests"]["units"]))
        self.assertIn("shard 1of2: 2 of 3 classes, 3 of 4 test cases", self.pipe("log", "s/X.Tests@1of2").stdout)
        self.project(A__one="", B__two="forgets")
        r = self.run_it(4, "s/X.Tests")
        self.assertEqual("B is in no shard: its 1 test cases did not run", r["findings"][0]["message"])
        self.project(A__one="")
        self.assertEqual(1, self.run_it(0, "s/X.Tests")["tests"]["run"], "a shard without a class is no fault")

    def test_the_timing_tests_run_by_themselves(self):
        self.timed = True
        self.write("managed/tests/X.Tests/X.Tests.timing", "# why\nB.slow   # it measures\n")
        self.project(A__one="", B__slow="", B__two="")
        self.assertEqual({"A": [1, 1.25], "B": [1, 1.25]}, self.run_it(0)["tests"]["units"])
        self.assertEqual(2, self.run_it(0, "s/X.Tests")["tests"]["run"])
        self.assertEqual({"B": [1, 1.25]}, self.run_it(0, "timing/X.Tests")["tests"]["units"])
        self.write("managed/tests/X.Tests/X.Tests.timing", "B.slow\nB.gone\n")
        self.assertEqual("X.Tests.timing names B.gone, which is no test", self.finding(self.run_it(1, "timing/X.Tests"))[3])


class ThePackages(MadeUp):
    def test_an_update_writes_into_the_file_where_the_step_stands(self):
        """fetch.py update, after the list of packages changed. Here the steps bring what a file of the repository says."""
        self.write("run/bring.py", 'import os, sys\nopen(os.environ["PIPE_OUT"] + "/x", "w").write(open(sys.argv[1]).read())\n')
        step = '# why {0}\n[step.{0}]\nrun = "run/bring.py {0}.txt"\nkind = "fetch"\nsha256 = "{1}"\nwhy = "x"\n'
        files = {"pipeline/steps.toml": "first", "pipeline/checks/a.toml": "second", "pipeline/checks/b.toml": "third"}
        for path, name in files.items():
            self.write(path, step.format(name, "0" * 64) + '[step.other]\nsha256 = "1"\n')
            self.write(f"{name}.txt", name)
        update = [sys.executable, f"{KILN}/pipeline/run/fetch.py", "update"]
        subprocess.run([*update, "second"], cwd=self.repo, check=True, capture_output=True)
        read = lambda path: open(f"{self.repo}/{path}", encoding="utf-8").read()  # noqa: E731
        want = {name: hashlib.sha256(name.encode()).hexdigest() for name in files.values()}
        text = lambda name, sha: step.format(name, sha) + '[step.other]\nsha256 = "1"\n'  # noqa: E731
        self.assertEqual({p: text(n, want[n] if n == "second" else "0" * 64) for p, n in files.items()}, {p: read(p) for p in files})
        subprocess.run(update, cwd=self.repo, check=True, capture_output=True)
        self.assertEqual({p: text(n, want[n]) for p, n in files.items()}, {p: read(p) for p in files})
        r = subprocess.run([*update, "fourth"], cwd=self.repo, capture_output=True, text=True)
        self.assertEqual((1, "fetch: fourth is no fetch step\n"), (r.returncode, r.stderr))


if __name__ == "__main__":
    unittest.main()

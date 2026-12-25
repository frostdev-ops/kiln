# SPDX-License-Identifier: MIT
"""pipe check, pipe fix and the check that finds forgotten checks, on a made-up repository."""
import os
import subprocess
import sys

from tests.made_up import GIT, PIPE, MadeUp, SmallBuild
import complete

CHECKS = '''
schema = 1

[check.says]
run = "run/says.sh 42"
why = "the program says 42"
deps = ["prog"]
tier = "full"

[check.unit]
discover = "tests/test_*.py"
run = "run/unit.sh {name}"
why = "the unit tests: {name}"
tier = "merge"

[check.table]
run = "run/table.sh --check"
fix = "run/table.sh"
fixes = ["gen/*.txt"]
src = ["src/value.txt", "gen/*.txt"]
why = "gen/ is what value.txt makes"
tier = "edit"

[check.slow]
run = "run/slow.sh"
src = ["src/value.txt"]
why = "a long one"
tier = "nightly"

[check.finished]
run = "run/slow.sh"
src = ["release:*"]
why = "the finished folder"
tier = "release"
'''
STEPS = '''
[input.release]
why = "a finished folder"

[step.header]
run = "run/header.sh"
why = "value.h"
kind = "build"
src = ["src/value.txt"]
out = ["value.h"]

[step.prog]
run = "run/prog.sh"
why = "the program"
kind = "build"
src = ["src/*.cpp", "src/*.h"]
deps = ["header"]
out = ["bin/*"]
'''
TABLE = '''
#!/bin/bash
set -e
to=$PIPE_OUT; [ "$1" = --check ] && to=$TMPDIR
mkdir -p "$to/gen"
for w in $(cat src/value.txt); do echo "made from $w" >"$to/gen/$w.txt"; done
if [ "$1" = --check ]; then diff -r "$to/gen" gen; fi
'''


class Checks(SmallBuild):
    def setUp(self):
        super().setUp()
        self.steps(STEPS)
        self.write("pipeline/checks/a.toml", CHECKS)
        self.write("run/unit.sh", '#!/bin/sh -e\nexec python3 -m unittest "tests.$1"\n')
        self.write("run/table.sh", TABLE)
        self.write("run/slow.sh", "#!/bin/sh\necho slow\n")
        self.write("gen/42.txt", "made from 42\n")
        self.commit("the main line")
        self.git("checkout", "-q", "-b", "work")

    def ran(self):
        return sorted(os.listdir(f"{self.runs}/{self.newest_run()}/steps"))

    def test_only_what_the_change_touches(self):
        self.assertIn("0 files", self.pipe("check", want=0).stdout)
        self.write("docs/notes.md", "nobody reads this either\n")
        self.assertIn("no check of the full check is touched", self.pipe("check", want=0).stdout)
        self.write("tests/test_b.py", "import unittest\n\n\nclass B(unittest.TestCase):\n    def test_b(self):\n        self.assertEqual(1, 2)\n")
        r = self.pipe("check", want=1)  # nobody added the new file, and it is seen
        self.assertEqual(["unit~test_b"], self.ran())
        self.assertIn("1 != 2", self.pipe("log", "unit/test_b", want=0).stdout, r.stdout)
        os.unlink(f"{self.repo}/tests/test_b.py")
        self.write("src/word.h", '#define WORD "%d\\n" // the same\n')
        self.pipe("check", want=0)
        self.assertEqual(["header", "prog", "says"], self.ran())  # through what it depends on
        self.commit("on the branch")
        self.pipe("check", "--fresh", want=0)
        self.assertEqual(["header", "prog", "says"], self.ran())  # a commit of the branch counts like a change nobody committed

    def test_nightly_checks_are_named_and_not_run(self):
        self.write("src/value.txt", "42\n\n")
        r = self.pipe("check", want=0)
        self.assertNotIn("slow", self.ran())
        self.assertIn("only in the nightly tier: slow", r.stdout)

    def test_a_changed_entry_and_a_file_that_went(self):
        text = CHECKS.replace('why = "a long one"', 'why = "a long one"\nlimit_s = 9').replace('run/says.sh 42', 'run/says.sh  42 ')
        self.write("pipeline/checks/a.toml", text)
        r = self.pipe("check", "--plan", want=0).stdout
        self.assertRegex(r, r"says +full +1 .*its entry changed")
        self.assertRegex(r, r"slow +nightly +1 +TOUCHED by its entry changed")
        self.assertNotRegex(r, r"table .*TOUCHED|table .*because")
        self.write("pipeline/checks/a.toml", CHECKS)
        os.unlink(f"{self.repo}/gen/42.txt")
        self.write("gen/7.txt", "x\n")
        self.assertRegex(self.pipe("check", "--plan", want=0).stdout, r"table +edit +1 .*gen/42.txt is gone")

    def test_what_a_change_is_compared_with(self):
        self.write("src/value.txt", "42 \n")
        self.commit("one")
        self.assertIn("table", self.pipe("check", "--plan", want=0).stdout.split("of the full check, not run now")[0])
        r = self.pipe("check", "--plan", "--base", "HEAD", want=0).stdout
        self.assertIn("0 of 5 checks", r)
        self.assertIn("there is no commit 'nonsense'", self.pipe("check", "--base", "nonsense", want=4).stdout)
        self.git("branch", "-m", "main", "old")
        self.assertIn("neither origin/main nor main", self.pipe("check", want=4).stdout)

    def test_named_checks_and_tiers(self):
        self.pipe("check", "table", "unit", want=0)
        self.assertEqual(["table", "unit~test_a"], self.ran())
        self.pipe("check", "un*", want=0)
        self.assertEqual(["unit~test_a"], self.ran())
        self.assertIn("Did you mean table", self.pipe("check", "tabel", want=4).stdout)
        self.pipe("check", "--full", want=0)
        self.assertEqual(["header", "prog", "says", "table", "unit~test_a"], self.ran())
        self.pipe("check", "--tier", "edit", want=0)
        self.assertEqual(["table"], self.ran())
        self.assertIn("leave out --full", self.pipe("check", "table", "--full", want=4).stdout)
        self.assertIn("--input release=DIR", self.pipe("check", "--release", want=4).stdout)
        os.makedirs(f"{self.home}/done")
        with open(f"{self.home}/done/a.zip", "w", encoding="ascii") as f:
            f.write("x")
        self.pipe("check", "--release", "--input", f"release={self.home}/done", want=0)
        self.assertEqual(["finished"], self.ran())

    def test_the_plan_lists_every_check(self):
        r = self.pipe("check", "--full", "--plan", want=0).stdout
        for name in ("says", "unit", "table", "slow", "finished"):
            self.assertRegex(r, rf"(?m)^  {name} ")
        self.assertIn("3 of 5 checks", r)
        self.assertIn("header", r)
        self.assertFalse(os.path.exists(self.runs))

    def test_a_machine_that_cannot_is_no_red_check(self):
        self.write("pipeline/checks/a.toml", CHECKS.replace('why = "gen/ is', 'needs = ["no-such-program"]\nwhy = "gen/ is'))
        r = self.pipe("check", "table", want=3)
        self.assertIn("does not offer no-such-program", r.stdout)


class Fix(Checks):
    def setUp(self):
        super().setUp()
        self.write("src/value.txt", "42 43\n")
        self.write("gen/old.txt", "from a value that is gone\n")
        self.write("gen/42.txt", "somebody typed here\n")

    test_only_what_the_change_touches = test_nightly_checks_are_named_and_not_run = test_a_changed_entry_and_a_file_that_went = None
    test_what_a_change_is_compared_with = test_named_checks_and_tiers = test_the_plan_lists_every_check = None
    test_a_machine_that_cannot_is_no_red_check = None

    def folder(self):
        return {n: open(f"{self.repo}/gen/{n}", encoding="ascii").read() for n in sorted(os.listdir(f"{self.repo}/gen"))}

    def test_fix_writes_the_files_and_the_check_is_green(self):
        self.assertIn("fix: pipe fix table", self.pipe("check", "table", want=1).stdout)
        r = self.pipe("fix", "table", want=0).stdout
        self.assertRegex(r, r"(?s)changed +gen/42.txt.*new +gen/43.txt.*removed +gen/old.txt")
        self.assertEqual({"42.txt": "made from 42\n", "43.txt": "made from 43\n"}, self.folder())
        self.pipe("check", "table", want=0)
        self.assertIn("as they should be", self.pipe("fix", "table", want=0).stdout)

    def test_fix_needs_no_build_image(self):
        self.pipe("fix", "table", want=0, PIPE_SEAL="auto")
        self.assertEqual({"42.txt": "made from 42\n", "43.txt": "made from 43\n"}, self.folder())
        self.assertEqual("none", self.result("table.fix")["seal"])

    def test_a_patch_leaves_the_working_tree_alone(self):
        before, status = self.folder(), self.git("status", "--porcelain")
        self.pipe("fix", "table", "--patch", f"{self.home}/table.patch", want=0)
        self.assertEqual((before, status), (self.folder(), self.git("status", "--porcelain")))
        self.git("apply", f"{self.home}/table.patch")
        self.assertEqual({"42.txt": "made from 42\n", "43.txt": "made from 43\n"}, self.folder())

    def test_what_cannot_be_made(self):
        self.assertIn("unit/test_a has no generated files", self.pipe("fix", "unit", want=4).stdout)
        self.write("run/table.sh", "#!/bin/sh\necho no; exit 1\n")
        before = self.folder()
        r = self.pipe("fix", "table", want=1).stdout
        self.assertIn("again: pipe fix table", r)
        self.assertEqual(before, self.folder())


class Forgotten(MadeUp):
    """complete.py: every kind of file it must notice, and every line of not-a-check.toml that no longer holds."""

    def setUp(self):
        super().setUp()
        self.steps("")
        self.write("run/unit.sh", "#!/bin/sh\n")
        self.write("pipeline/checks/a.toml", 'schema = 1\n[check.unit]\ndiscover = "a/test_*.py"\nrun = "run/unit.sh"\nwhy = "w"\n'
                                             'tier = "full"\nclass = "pure"\nowner = "o"\nprotects = "p"\ncovers = ["b/gen.py"]\n')
        self.write("a/test_one.py", "")
        self.write("b/gen.py", 'ap.add_argument("--check")\n')

    def found(self):
        return [f"{p}: {t}" for p, t in complete.findings(self.repo)[0]]

    def excuse(self, text):
        self.write("pipeline/checks/not-a-check.toml", "schema = 1\n[files]\n" + text)

    def test_everything_has_a_place(self):
        self.assertEqual([], self.found())
        r = subprocess.run([sys.executable, f"{PIPE}/complete.py", self.repo], capture_output=True, text=True, env={**os.environ, **GIT})
        self.assertEqual((0, "2 files look like a check; 2 belong to an entry, 0 have a reason not to; 0 findings\n"), (r.returncode, r.stdout))

    def test_a_new_file_without_an_entry(self):
        for path, text in (("c/test_new.py", ""), ("c/new_test.py", ""), ("native/x/tests/new_test.sh", ""), ("native/x/test-new.sh", ""),
                           ("launcher/tests/new.spec.ts", ""), ("c/New.Tests.csproj", ""), ("crates/a/tests/new.rs", ""), ("schema/tests/new.mjs", ""),
                           ("c/tool.py", 'p.add_argument("--check", action="store_true")\n'), ("c/tool.sh", "case $1 in\n  --check) c=1 ;;\nesac\n"),
                           ("c/tool.ts", 'if (process.argv.includes("--check")) {}\n')):
            with self.subTest(path):
                self.write(path, text, mode=0o644)
                got = self.found()
                self.assertEqual(1, len(got), got)
                self.assertRegex(got[0], rf"^{path}: (looks like a test|is a tool with --check) and no entry runs it")
                os.unlink(f"{self.repo}/{path}")
        self.write("c/caller.py", 'subprocess.run(["tool.py", "--check"])\n')  # only calls one
        self.write("native/third_party/x/tests/a_test.sh", "")
        self.assertEqual([], self.found())

    def test_a_script_of_an_entry_brings_what_it_calls(self):
        self.write("a/test_one.py", 'run("a/deep/helper_test.py")\nrun("only_once_test.sh")\nrun("test_twice.py")\n')
        for p in ("a/deep/helper_test.py", "far/only_once_test.sh", "far/test_twice.py", "a/deep/test_twice.py"):
            self.write(p, "")
        self.assertEqual(["far/test_twice.py"], [x.split(":")[0] for x in self.found()])  # a name that is there twice means the one below it

    def test_a_comment_brings_nothing(self):
        self.write("c/test_new.py", "")
        for text in ('#!/usr/bin/env python3\n"""test_new.py checks the same.\n"""\n', "# as test_new.py\n", "  // test_new.py\n"):
            self.write("a/test_one.py", text)
            self.assertEqual(["c/test_new.py"], [x.split(":")[0] for x in self.found()])
        self.write("a/test_one.py", '"""x"""\nrun("test_new.py")  # and it runs\n')
        self.assertEqual([], self.found())

    def test_reasons(self):
        self.write("c/test_new.py", "")
        self.excuse('"c/*.py" = "needs a running game, a person starts it"\n')
        self.assertEqual([], self.found())
        self.excuse('"c/*.py" = "later"\n')
        self.assertIn("needs a reason", self.found()[0])
        self.excuse('"c/*.py" = "needs a running game, a person starts it"\n"d/*.py" = "a folder that went away"\n"a/*.py" = "somebody forgot this line"\n')
        got = self.found()
        self.assertEqual(2, len(got), got)
        self.assertIn("'d/*.py' matches no file", got[0])
        self.assertIn("'a/*.py' belongs to unit", got[1])

    def test_a_reason_counts_more_than_a_name_in_a_message(self):
        self.write("a/test_one.py", 'skip("far/build_test.sh builds the tool")\n')
        self.write("far/build_test.sh", 'run("inner_test.py")\n')
        self.write("far/inner_test.py", "")
        self.excuse('"far/build_test.sh" = "needs a compiler that no machine has"\n')
        self.assertEqual(["far/inner_test.py"], [x.split(":")[0] for x in self.found()])  # nor does it bring what the script would run

    def test_an_entry_says_who_and_when(self):
        self.write("pipeline/checks/b.toml", 'schema = 1\n[check.other]\nrun = "run/unit.sh"\nwhy = "w"\ntier = "full"\ncovers = ["gone/*.py"]\n')
        got = self.found()
        self.assertIn("[check.other] does not say its class, owner, protects", got[0])
        self.assertIn("covers 'gone/*.py', and no such file is there", got[1])

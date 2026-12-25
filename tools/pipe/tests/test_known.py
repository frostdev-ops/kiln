# SPDX-License-Identifier: MIT
"""A folder is released only if whole green runs of release-checks and release-gate saw exactly its content; and `pipe prove` finds one changed source line
and one changed byte in the store. Every fault is planted here once."""
import json
import os
import shutil
import tempfile
import types
import unittest

from tests.world import OLD, V, World, put, read, run

import known
import release

NONE = "no whole green run of release-checks is known for exactly these files"
NO_LAB = "no whole green run of release-gate is known for exactly these files"


class Refused(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        tmp = tempfile.TemporaryDirectory(prefix="pipe-test-", ignore_cleanup_errors=True)
        cls.addClassCleanup(tmp.cleanup)
        cls.w = World(f"{tmp.name}/w")
        cls.addClassCleanup(cls.w.close)

    def setUp(self):
        for d in ("runs", "runs-of-the-door"):
            shutil.rmtree(f"{self.w.base}/{d}", ignore_errors=True)
        self.zip = f"{self.w.release}/runtime/kiln-runtime-{V}.zip"
        self.sums = read(f"{self.w.release}/SHA256SUMS")

    def asked(self, needle, code=1):
        r = self.w.pipe("plan", f"release:{V}", *self.w.inputs())
        self.assertIn(needle, r.out)
        self.assertEqual(code, r.code, r.out)
        return r.out

    def commit_after(self, path, text):
        self.addCleanup(self.w.git, "reset", "-q", "--hard", self.w.git("rev-parse", "HEAD"))
        put(f"{self.w.kiln}/{path}", text, 0o755 if path.endswith(".sh") else 0o644)
        self.w.commit("one more")

    def test_one_changed_byte(self):
        self.w.check_whole()
        self.asked("checked as a whole", 0)
        with open(self.zip, "rb") as f:
            was = f.read()
        self.addCleanup(put, self.zip, was)
        put(self.zip, was[:-1] + bytes([was[-1] ^ 1]))
        self.assertIn(f"saw another runtime/kiln-runtime-{V}.zip", self.asked(NONE))
        r = self.w.pipe("run", f"release:{V}", *self.w.inputs())
        self.assertEqual(1, r.code, r.out)
        self.assertIn(NONE, r.out)
        self.assertFalse(os.path.exists(f"{self.w.state}/{V}/ledger.jsonl"), "nothing was written about it")

    def test_labs_that_nobody_ran(self):
        self.w.check_whole(targets=("release-checks",))
        said = self.asked(NO_LAB + ", so this folder is not released: no run of it is known at all\ncheck it: pipe run release-gate --input release=DIR")
        self.assertNotIn(NONE, said)
        self.commit_after("pipeline/run/gate-lab.sh", "#!/bin/sh\nexit 1\n")
        self.w.check_whole(want=1, targets=("release-gate",))
        said = self.asked(NO_LAB)
        self.assertIn("its answer is FAIL", said)
        shutil.rmtree(f"{self.w.base}/runs")
        self.assertIn(NONE, self.asked(NO_LAB))   # both are said at once

    def test_one_run_with_both(self):
        """As the target release does it. Without a [build] table the machine's store has to know what the steps saw."""
        toml = f"{self.w.kiln}/pipeline/checks/release.toml"
        self.commit_after("pipeline/checks/release.toml", read(toml) + '[target.both]\nwhy = "both"\nsteps = ["release-checks", "release-gate"]\n')
        self.w.check_whole(targets=("both",))
        self.assertRegex(self.asked("checked as a whole", 0), r"(?m)^checked as a whole: both-[0-9a-f]{8}-1$")

    def test_a_folder_made_outside_the_lane_of_releases(self):
        """What it took from the store there may have been left by a branch that nobody read."""
        for path, more in (("pipeline/steps.toml", '[step.made]\nrun = "pipeline/run/check-cli.sh"\nwhy = "a part"\nkind = "pack"\n'),
                           ("pipeline/checks/release.toml", '[target.both]\nwhy = "both"\nsteps = ["made", "release-checks", "release-gate"]\n')):
            self.commit_after(path, read(f"{self.w.kiln}/{path}") + more)
        names = set()
        for lane, why in (("", "it made the folder with what any run on that machine may have left in its store, not in the lane of releases"),
                          ("release", "made was built outside the build image")):   # that is the next question
            r = self.w.pipe("run", "both", "--input", f"release={self.w.release}", PIPE_TRUST=lane, PIPE_SEAL="none")
            self.assertEqual(0, r.code, r.out)
            names.add(r.out.split("  run ", 1)[1].split()[0])
            self.assertIn(why, self.asked(NONE))
        self.assertEqual(2, len(names), "the answer of one lane is none in the other")

    def test_an_accept_that_was_taken_back(self):
        data = f"docs/kiln/release-notes/{V}.toml"
        was = read(f"{self.w.kiln}/{data}")
        self.commit_after("pipeline/run/check-cli.sh", """#!/bin/sh
echo '{"findings": [{"file": "kiln", "message": "too new"}]}' >"$PIPE_REPORT"
exit 1
""")
        lines = "".join(f'\n[[accept]]\ncheck = "{c}"\nfile = "kiln"\nfinding = "too new"\nreason = "known"\n'
                        for c in ("check-cli", f"check-each/kiln-runtime-{V}", f"check-each/kiln-server-{V}"))
        self.commit_after(data, was + lines)
        self.w.check_whole()
        self.asked("checked as a whole", 0)
        self.commit_after(data, was)
        self.assertIn("check-cli was accepted there by an [[accept]] that this checkout's data file has no more", self.asked(NONE))

    def test_a_file_more_and_a_mode(self):
        self.w.check_whole()
        more = f"{self.w.release}/sdk/more.txt"
        put(more, "x")
        self.addCleanup(lambda: os.path.exists(more) and os.unlink(more))
        self.assertIn("saw no sdk/more.txt", self.asked(NONE))
        os.unlink(more)
        self.addCleanup(os.chmod, self.zip, 0o644)
        os.chmod(self.zip, 0o755)
        self.assertIn(f"saw another runtime/kiln-runtime-{V}.zip", self.asked(NONE))

    def test_a_check_that_never_ran(self):
        for one in ("check-sums", "check-cli"):   # each by itself, and the target without the last of them
            self.assertEqual(0, self.w.pipe("run", one, "--input", f"release={self.w.release}").code)
        r = self.w.pipe("run", "release-checks", "--only", "check-cli", "--input", f"release={self.w.release}")
        self.assertEqual(0, r.code, r.out)
        self.assertIn("it left out check-", self.asked(NONE))

    def test_a_check_that_came_later(self):
        self.w.check_whole()
        toml = f"{self.w.kiln}/pipeline/checks/release.toml"
        self.commit_after("pipeline/checks/release.toml", read(toml).replace('"check-each"]', '"check-each", "check-new"]') +
                          '[check.check-new]\nrun = "pipeline/run/check-cli.sh"\nsrc = ["release:**"]\nwhy = "new"\n')
        self.assertIn("it left out check-new", self.asked(NONE))
        self.w.check_whole()
        self.asked("checked as a whole", 0)

    def test_a_red_run_and_a_dirty_one(self):
        path = f"{self.w.kiln}/pipeline/run/check-cli.sh"
        was = read(path)
        self.addCleanup(put, path, was, 0o755)
        put(path, "#!/bin/sh\necho more\n", 0o755)
        self.w.check_whole()   # with a change that nobody committed
        put(path, was, 0o755)
        self.assertIn("changes that are in no commit", self.asked(NONE))
        self.commit_after("pipeline/run/check-cli.sh", "#!/bin/sh\nexit 1\n")
        self.w.check_whole(want=1)
        self.assertIn("its answer is FAIL", self.asked(NONE))

    def test_what_the_door_brought(self):
        """A run of another machine: this store knows nothing of it, and the folder with its results is enough."""
        self.w.check_whole()
        os.rename(f"{self.w.base}/runs", f"{self.w.base}/runs-of-the-door")
        for p in os.listdir(f"{self.w.base}/runs-of-the-door"):   # what a door keeps of a run
            for n in ("accept.jsonl", "alive", "made"):
                shutil.rmtree(f"{self.w.base}/runs-of-the-door/{p}/{n}", ignore_errors=True)
        shutil.rmtree(f"{self.w.base}/store")
        self.assertIn("nobody knows the environment of check-each/", self.asked(NONE))   # no [build] in the data file, so no commit says it
        self.addCleanup(self.w.git, "reset", "-q", "--hard", self.w.git("rev-parse", "HEAD"))
        with open(f"{self.w.kiln}/docs/kiln/release-notes/{V}.toml", "a", encoding="utf-8") as f:
            f.write('\n[build]\nnexus = "off"\n')
        self.w.commit("how it is built")
        self.w.check_whole()
        shutil.rmtree(f"{self.w.base}/runs-of-the-door")
        os.rename(f"{self.w.base}/runs", f"{self.w.base}/runs-of-the-door")
        shutil.rmtree(f"{self.w.base}/store")
        self.asked("checked as a whole", 0)

    def test_another_value_than_the_release_has(self):
        self.addCleanup(self.w.git, "reset", "-q", "--hard", self.w.git("rev-parse", "HEAD"))
        with open(f"{self.w.kiln}/docs/kiln/release-notes/{V}.toml", "a", encoding="utf-8") as f:
            f.write('\n[build]\nnexus = "off"\n')
        self.w.commit("how it is built")
        r = self.w.pipe("run", "release-checks", "--input", f"release={self.w.release}", KILN_NEXUS_ENABLED="1")
        self.assertEqual(0, r.code, r.out)
        self.assertIn("ran with another KILN_NEXUS_ENABLED than docs/kiln/release-notes/", self.asked(NONE))


class Proved(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        tmp = tempfile.TemporaryDirectory(prefix="pipe-test-", ignore_cleanup_errors=True)
        cls.addClassCleanup(tmp.cleanup)
        cls.w = w = World(f"{tmp.name}/w")
        cls.addClassCleanup(w.close)
        w.prepare()
        cls.path = f"{w.state}/{V}/{w.receipt[:12]}/in/receipt.json"
        cls.receipt = json.loads(read(cls.path))

    def proof(self, receipt=None, *more):
        path = self.path
        if receipt:
            path = f"{self.w.base}/other.json"
            put(path, json.dumps(receipt))
        return self.w.pipe("prove", path, *more)

    def other(self, **more):
        """The receipt with something else about the run of release-checks."""
        checks, *labs = self.receipt["checked"]
        return {**self.receipt, "checked": [{**checks, **more}, *labs]}

    def test_the_receipt_names_the_run_and_no_place(self):
        checks, labs = self.receipt["checked"]
        self.assertRegex(checks["run"], "^release-checks-[0-9a-f]{8}-1$")
        self.assertRegex(labs["run"], "^release-gate-[0-9a-f]{8}-1$")
        self.assertEqual({"check-sums", "check-cli", f"check-each/kiln-runtime-{V}", f"check-each/kiln-server-{V}"}, {s["step"] for s in checks["steps"]})
        self.assertEqual({"gate-ready", "gate-lab"}, {s["step"] for s in labs["steps"]})
        self.assertEqual({"check-sums", "pc-signed", "pc-scan"}, {s["step"] for s in self.receipt["pc-checks"]})
        self.assertNotIn(self.w.base, read(self.path))
        self.assertIsNone(next(s for s in self.receipt["pc-checks"] if s["step"] == "pc-scan")["env"])
        r = self.proof(None, "--input", f"release={self.w.release}")
        self.assertEqual(0, r.code, r.out)
        self.assertIn("1 keys hold a value of the machine and are taken as said", r.out)

    def test_the_checks_before_the_freeze(self):
        """The receipt names the full check, and the one of what was touched since the release before. Without them it is made too, and says so."""
        self.assertEqual([], self.receipt["before_freeze"])
        l = types.SimpleNamespace(tree=types.SimpleNamespace(repo=self.w.kiln, env=None, commit=self.w.git("rev-parse", "HEAD")))
        built, places = self.receipt["commit"], [f"{self.w.base}/before"]
        first = self.w.git("rev-list", "--max-parents=0", "HEAD").splitlines()[0]
        full, touched = "pipe check --full", f"pipe check --base v{OLD}"
        self.w.git("tag", "-f", f"v{OLD}", built)
        self.w.git("tag", "-f", f"v{V}", built)       # not the one before, and a test build is none
        self.w.git("tag", "-f", "v99.0.0", built)

        def made(name, target, commit=built, answer="PASS", dirty=False, **more):
            run = f"{places[0]}/{name}"
            put(f"{run}/plan.json", json.dumps({"target": target, "commit": commit, "dirty": dirty, "steps": [{"step": "x"}], "answer": answer, **more}))
        real, state = known.runs_.Runs, known.report.state
        self.addCleanup(setattr, known.runs_, "Runs", real)
        self.addCleanup(setattr, known.report, "state", state)
        known.runs_.Runs = lambda place: types.SimpleNamespace(all=lambda: [types.SimpleNamespace(name=n, plan=lambda n=n: json.loads(read(f"{place}/{n}/plan.json")))
                                                                            for n in sorted(os.listdir(place))])
        known.report.state = lambda run: {"answer": run.plan()["answer"]}
        os.makedirs(places[0])
        self.assertEqual(([], [full, touched]), known.before_freeze(l, built, V, places))
        made("a-red", "check:full", answer="FAIL")
        made("b-dirty", "check:full", dirty=True)
        made("c-elsewhere", "check:full", commit=first if first != built else "0" * 40)
        made("d-no-base", "check:changed")
        made("e-young", "check:changed", base=["0" * 40])
        self.assertEqual(([], [full, touched]), known.before_freeze(l, built, V, places))
        made("f-full", "check:full")
        made("g-touched", "check:changed", base=[built])
        found, open_ = known.before_freeze(l, built, V, places)
        self.assertEqual([], open_)
        self.assertEqual([("f-full", full, []), ("g-touched", touched, [built])], [(r["run"], r["asked"], r["base"]) for r in found])

    def test_one_source_line(self):
        w = self.w
        self.addCleanup(w.git, "checkout", "-q", "main")
        w.git("checkout", "-q", "-b", "other")
        with open(f"{w.kiln}/pipeline/run/check-cli.sh", "a", encoding="utf-8") as f:
            f.write("# one more line\n")
        w.commit("one line")
        top = w.git("rev-parse", "HEAD")
        r = self.proof(self.other(commit=top))
        self.assertEqual(1, r.code, r.out)
        self.assertIn("WRONG  check-cli: its inputs give the key", r.out)

    def test_one_byte_of_the_folder(self):
        other = f"{self.w.base}/copy"
        run("cp", "-a", self.w.release, other)
        with open(f"{other}/README.txt", "a", encoding="utf-8") as f:
            f.write(" ")
        r = self.proof(None, "--input", f"release={other}")
        self.assertEqual(1, r.code, r.out)
        self.assertIn("WRONG  release:README.txt: it is another file", r.out)

    def test_a_check_less_and_a_red_one(self):
        steps = self.receipt["checked"][0]["steps"]
        r = self.proof(self.other(steps=steps[1:]))
        self.assertIn(f"WRONG  {steps[0]['step']}: the commit has this check, the receipt does not", r.out)
        r = self.proof(self.other(steps=[{**steps[0], "verdict": "FAIL"}, *steps[1:]]))
        self.assertIn(f"WRONG  {steps[0]['step']}: it is FAIL, and nobody accepted that", r.out)
        r = self.proof({**self.receipt, "checked": self.receipt["checked"][:1]})
        self.assertIn("WRONG  gate-lab: the commit has this check, no run of the receipt does", r.out)


if __name__ == "__main__":
    unittest.main()

# SPDX-License-Identifier: MIT
"""A run that outlives the connection it was started over, and effects that wait for their machine."""
import json
import os
import subprocess
import sys
import time
import unittest

from tests.made_up_door import EFFECT, Several


class Effects(Several):
    def setUp(self):
        super().setUp()
        self.slow(0, EFFECT, '"after"')
        self.write("run/sign.sh", f'#!/bin/sh -e\n[ "$1" = verify ] && exec test -s "$PIPE_OUT/signed"\necho x >>"{self.home}/ran-sign"\n'
                                  '"$PIPE_DEP/prog/bin/prog" >"$PIPE_OUT/signed"\n')
        self.write("run/after.sh", '#!/bin/sh -e\ngrep -q 42 "$PIPE_DEP/sign/signed"\n')
        self.commit()

    def test_an_effect_waits_for_its_machine(self):
        p = self.home_run(wait=False)
        self.until(lambda: any(e["ev"] == "wait" for e in self.lines()), "the effect waits")
        status = subprocess.run([sys.executable, f"{self.repo}/tools/pipe/pipe", "status"], cwd=self.repo, env=self.place("one"), capture_output=True, text=True)
        self.assertIn("waits for the pc: sign", status.stdout)
        self.assertEqual(0, self.ran("sign"))
        self.helper("pc", "all", "--kinds", "effect", "--has", "pc")
        self.ended(p, "one")
        self.assertEqual(("pc", "one"), (self.where()["sign"], self.where()["after"]))
        self.assertEqual(1, self.ran("sign"))

    def test_nobody_comes(self):
        self.home_run(want=3, PIPE_PC_WAIT_S="1")
        self.assertIn("this machine does not offer pc", self.said("one"))

    def test_a_step_that_was_never_started_is_not_green(self):
        with open(f"{self.repo}/tools/pipe/execute.py", "a", encoding="utf-8") as f:   # a fault planted in the engine's loop
            f.write("\n\nEngine._waits_for_others = lambda self: False\n")
        self.commit()
        self.home_run(want=3)

    def test_without_a_door_it_does_not_wait(self):
        p = self.start("one", "run", "all")
        self.ended(p, "one", 3)


class Hold(Several):
    def test_the_connection_ends_and_the_run_goes_on(self):
        self.slow(5)
        self.door.connect("", self.box("one"))
        words = ("hold", "--post", self.box("one"), "--unit", "t1", "--", "run", "all", "--cores", "2", "--ram-gb", "2")
        first = self.start("one", *words, PIPE_DETACH="process")
        self.until(lambda: self.ran(1) + self.ran(2) >= 1, "the first slow step")
        self.kill(first)
        self.door.cut("")
        time.sleep(1)
        self.door.connect("", self.box("one"))
        second = self.start("one", *words, PIPE_DETACH="process")
        self.ended(second, "one")
        self.until(lambda: self.door.engine == ("none", {"exit": 0, "error": ""}), "the engine's end at the door")
        self.assertEqual((1, 1), (self.ran(1), self.ran(2)), "nothing ran twice")
        events = [json.loads(x) for x in self.door.journal[""][1].splitlines()]
        self.assertEqual(self.lines(), events, "the door has the whole journal, across both connections")
        self.assertEqual("PASS", self.door.results["slow1"][0]["verdict"])

    def test_an_engine_that_dies_is_started_again(self):
        self.slow(3)
        p = self.start("one", "hold", "--post", self.box("one"), "--unit", "t2", "--", "run", "all", "--cores", "2", PIPE_DETACH="process", PIPE_DOOR_FIRST_S="1")
        self.until(lambda: any(e["ev"] == "start" and e["step"].startswith("slow") for e in self.lines()), "a slow step")
        os.kill(self.lines()[0]["pid"], 9)
        self.ended(p, "one")
        begins = [e["ev"] for e in self.lines()].count("begin")
        self.assertEqual(2, begins)

    def test_what_was_accepted_elsewhere_counts(self):
        self.slow(0, target='"says"')
        self.write("run/says.sh", '#!/bin/sh\necho \'{"verdict": "UNSURE", "message": "no baseline"}\' >"$PIPE_REPORT"\n')
        self.commit()
        self.home_run(want=2)
        self.door.cut("")
        r = self.made()["says"]
        self.door.accepted = [{"schema": 1, "t": "2026-01-02T03:04:05Z", "step": "says", "key": r["key"], "reason": "seen", "by": "t"}]
        self.home_run(machine="two")
        self.assertIn("accepted  says: seen (t)", self.said("two"))

    def test_the_door_says_stop(self):
        """A cold run hears it too, though it has no helpers."""
        self.slow(30)
        for machine, words in (("one", ()), ("two", ("--cold",))):
            p = self.home_run("all", *words, machine=machine, wait=False)
            self.until(lambda m=machine: any(e["ev"] == "start" and e["step"].startswith("slow") for e in self.lines(m)), "a slow step")
            self.door._say(self.door.talks[""], message={"schema": 1, "stop": 1})
            self.ended(p, machine, 5, 20)
            self.assertEqual("STOPPED", self.lines(machine)[-1]["verdict"])
            self.door.cut("")

    def test_what_killed_ones_left_is_tidied(self):
        """The folder of a killed helper goes when the next one starts, the rest after a time. What is in use stays."""
        import fcntl
        import tempfile
        from unittest import mock

        import hold
        place, temp, ago = f"{self.home}/tidy", f"{self.home}/temp", time.time() - 15 * 86400

        def folder(path, old=False, closed=False):
            os.makedirs(f"{path}/in")
            if closed:
                os.chmod(path, 0o555)
            if old:
                os.utime(path, (ago, ago))
            return path
        boxes = {n: folder(f"{place}/.post/{n}", n.startswith("old")) for n in ("killed", "busy", "old", "old-busy")}
        work = {n: folder(hold.work_folder(place, b), closed=True) for n, b in boxes.items() if n in ("killed", "busy")}
        rest = {n: folder(f"{where}/{n}", "old" in n) for where, n in ((f"{place}/.trees", "old"), (f"{place}/.trees", "new"), (place, ".work-old"), (place, ".work-new"),
                                                                     (place, "run-old"), (temp, "pipe-tree-old"), (temp, "pipe-tree-new"), (temp, "other-old"))}
        for n in ("busy", "old-busy"):
            f = open(f"{boxes[n]}/lock", "w")
            self.addCleanup(f.close)
            fcntl.flock(f, fcntl.LOCK_EX)
        self.addCleanup(os.chmod, work["busy"], 0o755)
        os.utime(boxes["old"], (ago, ago))
        os.utime(boxes["old-busy"], (ago, ago))
        with mock.patch.dict(os.environ, PIPE_RUNS=place), mock.patch.object(tempfile, "tempdir", temp):
            hold.tidy(self.repo)
        there = lambda d: sorted(n for n, p in d.items() if os.path.exists(p))
        self.assertEqual(["busy", "killed", "old-busy"], there(boxes))
        self.assertEqual(["busy"], there(work))
        self.assertEqual([".work-new", "new", "other-old", "pipe-tree-new", "run-old"], there(rest))

    def test_a_target_that_does_not_exist_is_said_at_once(self):
        p = self.start("one", "hold", "--post", self.box("one"), "--unit", "t3", "--", "run", "nothing", PIPE_DETACH="process")
        self.ended(p, "one")
        with open(f"{self.box('one')}/end.json", encoding="utf-8") as f:
            end = json.load(f)
        self.assertEqual(4, end["exit"])
        self.assertIn("nothing", end["error"])


if __name__ == "__main__":
    unittest.main()

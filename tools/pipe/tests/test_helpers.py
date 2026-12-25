# SPDX-License-Identifier: MIT
"""Helpers: machines that take steps of a run and may vanish at any time."""
import os
import signal
import subprocess
import textwrap
import time
import unittest

from tests.made_up_door import SLOW, Several
from tests import test_shards


class Helpers(Several):
    def test_a_helper_takes_what_does_not_fit(self):
        self.slow(4)
        h = self.helper("two")
        self.home_run()
        self.assertEqual({"one", "two"}, {self.where()[s] for s in ("slow1", "slow2")})
        self.assertEqual("two", self.made()[next(s for s, m in self.where().items() if m == "two")]["machine"])
        self.ended(h, "two")   # it leaves with the run
        self.assertEqual((1, 1), (self.ran(1), self.ran(2)))

    def test_a_lab_goes_to_a_helper_first(self):
        """Though there is room here, and with the folder where that machine has the game."""
        self.write("run/lab.sh", f'#!/bin/sh\necho "$KILN_LAB_GAME" >>{self.home}/games\n')
        labs = "".join(f'''
[step.lab{n}]
run = "run/lab.sh {n}"
why = "lab {n}"
kind = "lab"
deps = ["slow1"]
cores = 1
ram_gb = 0.25
''' for n in (1, 2))
        self.slow(2, SLOW.replace("cores = 2", "cores = 1\nram_gb = 0.25") + labs, target='"slow1", "slow2", "lab1", "lab2"')
        h = self.helper("two", KILN_LAB_GAME="/a/game")
        self.home_run(KILN_LAB_GAME="/another")
        self.assertEqual({"slow1": "one", "slow2": "one", "lab1": "two", "lab2": "two"}, {s: m for s, m in self.where().items() if s[:-1] in ("slow", "lab")})
        self.ended(h, "two")
        self.home_run(KILN_LAB_GAME="/another")   # nobody helps
        self.assertEqual({"one"}, {self.where()[s] for s in ("lab1", "lab2")})
        with open(f"{self.home}/games", encoding="ascii") as f:
            self.assertEqual(["/a/game"] * 2 + ["/another"] * 2, f.read().split())

    def test_a_helper_that_vanishes(self):
        self.slow(4)
        h = self.helper("two")
        p = self.home_run(wait=False)
        self.until(lambda: self.ran(1) + self.ran(2) == 2, "both slow steps")
        self.kill(h)
        began = time.monotonic()
        self.ended(p, "one")
        self.assertLess(time.monotonic() - began, 20)
        self.assertIn("two no longer helps (silent for", self.said("one"))
        self.assertEqual({"one"}, set(self.where().values()))
        self.assertEqual([], self.made()["slow1"]["tries"] + self.made()["slow2"]["tries"], "a lost helper is not a red try")

    def test_a_step_that_is_lost_on_the_way(self):
        self.slow(3)
        self.door.lose = 1
        h = self.helper("two")
        self.home_run()
        self.assertIn("two does not have slow", self.said("one"))
        self.assertEqual({"one"}, set(self.where().values()))
        self.ended(h, "two")

    def test_the_door_vanishes_and_the_run_ends_alone(self):
        self.slow(4)
        self.helper("two")
        p = self.home_run(wait=False)
        self.until(lambda: self.ran(1) + self.ran(2) == 2, "both slow steps")
        self.door.cut("")
        self.door.cut("two")
        self.ended(p, "one")
        self.assertEqual({"one"}, set(self.where().values()))

    def test_a_helper_ends_itself_when_nobody_speaks(self):
        self.slow(1)
        h = self.helper("two", PIPE_HOME_SILENT_S="3")
        self.ended(h, "two")
        self.assertIn("nothing was heard of the run", self.said("two"))

    def test_a_helper_with_other_files_takes_nothing(self):
        self.slow(3)
        other = f"{self.home}/other"
        subprocess.run(["git", "clone", "-q", self.repo, other], check=True)
        with open(f"{other}/run/slow.sh", "a", encoding="utf-8") as f:
            f.write("# another line\n")
        self.helper("two", cwd=other)
        self.home_run()
        self.assertEqual({"one"}, set(self.where().values()))
        self.assertIn("two does not take slow", self.said("one"))

    def test_a_red_step_on_a_helper_runs_again_here(self):
        self.slow(2)
        self.write("run/slow.sh", f'#!/bin/sh\necho "$$" >>"{self.home}/ran-$1"\nsleep 2\nexit $(($1 - 1))\n')
        self.commit()
        self.helper("two")
        self.home_run(want=1)
        r = self.made()["slow2"]
        self.assertEqual(("FAIL", 1, 2), (r["verdict"], len(r["tries"]), self.ran(2)))
        self.assertEqual("one", r["machine"], "the second try, with the whole repository in view, runs at home")

    def test_a_red_gate_ends_what_runs_on_a_helper(self):
        self.slow(30, SLOW.replace("slow2", "gate-now").replace("slow.sh 2", "gate.sh").replace('why = "slow 1"', 'why = "slow 1"\nneeds = ["big"]'),
                  '"slow1", "gate-now"')
        self.write("run/gate.sh", f'#!/bin/sh\nwhile ! [ -e "{self.home}/ran-1" ]; do sleep 0.1; done\nexit 1\n')
        self.commit()
        self.helper("two", "all", "--has", "big")
        began = time.monotonic()
        self.home_run(want=1)
        self.assertLess(time.monotonic() - began, 20)
        self.assertEqual("two", self.where()["slow1"])

    def test_a_build_goes_to_a_helper_and_its_result_to_everybody(self):
        self.slow(1, SLOW.replace('kind = "check"', 'kind = "build"\nout = ["said"]'))
        self.write("run/slow.sh", '#!/bin/sh -e\nsleep 2\n"$PIPE_DEP/prog/bin/prog" >"$PIPE_OUT/said"\n')
        self.commit()
        self.helper("two")
        self.home_run()
        self.assertIn("two", self.where().values())
        self.assertLessEqual({"slow1", "slow2"}, {n.split("/")[1] for n in self.bucket.objects if n.startswith("rec/")})

    def test_the_shards_of_a_check_run_split_by_the_times_of_the_run(self):
        """pipe check with a helper that has other times, or none: both machines must come to the same split."""
        self.write("t/P.classes", "Long 60\nMid 30\nSmall 20\nTiny 10\n")
        wait = 'time.sleep(float(open("run/word.txt").read()))\n'
        self.write("run/part.py", textwrap.dedent(test_shards.InARun.SCRIPT).replace("times = ", wait + "times = ", 1), mode=0o755)
        self.write("pipeline/checks/t.toml", textwrap.dedent('''
            schema = 1
            [check.t]
            discover = "t/*.classes"
            run = "run/part.py {path} {shard}"
            why = "the tests of {name}"
            src = ["tools/pipe/shards.py", "tools/pipe/formats.py", "run/word.txt"]
            split = "class"
            shards = 2
            cores = 2
            tier = "full"
            class = "pure"
            owner = "o"
            protects = "p"
            ram_gb = 0.25
            '''))
        self.write("run/word.txt", "0")
        self.commit()
        self.ended(self.start("one", "check", "--full", "--cores", "2", "--ram-gb", "2"), "one")   # the times are known here now
        self.write("run/word.txt", "4")
        self.commit()
        h = self.helper("two", "check:full")
        self.home_run("--full", command="check")
        self.ended(h, "two")
        self.assertEqual({"one", "two"}, set(self.where().values()))
        self.assertEqual([["Long"], ["Mid", "Small", "Tiny"]], [sorted(self.made()[f"t/P@{i}of2"]["tests"]["units"]) for i in (1, 2)])
        self.assertEqual(120, self.made()["t/P"]["tests"]["run"])

    def test_a_step_that_measures_time_stays_here(self):
        self.slow(1, SLOW.replace('why = "slow 1"', 'why = "slow 1"\nclass = "timing"').replace('why = "slow 2"', 'why = "slow 2"\nclass = "timing"'))
        self.helper("two")
        self.home_run()
        self.assertEqual({"one"}, set(self.where().values()))

    def test_a_target_that_only_the_run_knows(self):
        self.assertEqual(4, self.helper("two", "check:changed", connect=False).wait(30))
        self.assertIn("name the checks, or a tier", self.said("two"))


if __name__ == "__main__":
    unittest.main()

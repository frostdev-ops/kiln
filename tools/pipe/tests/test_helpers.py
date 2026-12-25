# SPDX-License-Identifier: MIT
"""Helpers: machines that take steps of a run and may vanish at any time."""
import hashlib
import os
import signal
import subprocess
import time
import unittest

from tests.made_up_door import SLOW, Several

PART = '''\
#!/usr/bin/env python3
import json, os, sys, time
sys.path.insert(0, "tools/pipe")
import shards
dep = os.environ["PIPE_DEP"]
if os.listdir(dep + "/two") != ["a"]: sys.exit("it takes only a, and sees " + str(os.listdir(dep + "/two")))
units = open(sys.argv[1]).read().split()
mine = shards.pick(units, sys.argv[2], json.load(open(dep + "/.times.json")))
time.sleep(2)
ran = {u: [1, 9.0 if u == "Tiny" else 1.0] for u in mine}
json.dump({"tests": {"run": len(mine), "units": ran, "whole": dict.fromkeys(units, 1)}}, open(os.environ["PIPE_REPORT"], "w"))
'''
SPLIT = '''
[step.two]
run = "run/two.sh"
why = "a build of two parts"
kind = "build"
out = ["*/x"]

[step.t]
discover = "t/*.classes"
run = "run/part.py {path} {shard}"
why = "the tests of {name}"
kind = "check"
src = ["tools/pipe/shards.py", "tools/pipe/formats.py"]
deps = ["two:a/*"]
cores = 2
split = "class"
shards = 2
'''

class Helpers(Several):
    def test_a_helper_takes_what_does_not_fit(self):
        self.slow(4)
        h = self.helper("two")
        self.home_run()
        self.assertEqual({"one", "two"}, {self.where()[s] for s in ("slow1", "slow2")})
        self.assertEqual("two", self.made()[next(s for s, m in self.where().items() if m == "two")]["machine"])
        self.ended(h, "two")   # it leaves with the run
        self.assertEqual((1, 1), (self.ran(1), self.ran(2)))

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

    def test_shards_that_take_a_part_of_a_build(self):
        """A helper splits by the times that the run knows, not by its own, and gets only the part that the step takes."""
        self.write("run/two.sh", '#!/bin/sh -e\nmkdir "$PIPE_OUT/a" "$PIPE_OUT/b"\necho A >"$PIPE_OUT/a/x"\necho B >"$PIPE_OUT/b/x"\n')
        self.write("run/part.py", PART, mode=0o755)
        self.write("t/P.classes", "Long\nMid\nTiny\n")
        self.slow(0, SPLIT, '"t"')
        self.ended(self.start("one", "run", "all", "--cores", "2", "--ram-gb", "2"), "one")
        self.assertEqual(["Long", "Tiny"], sorted(self.made()["t/P@1of2"]["tests"]["units"]))
        self.helper("two")
        self.home_run()
        self.assertEqual({"one", "two"}, {self.where()[f"t/P@{i}of2"] for i in (1, 2)}, self.said("one"))
        self.assertEqual(["Tiny"], [*self.made()["t/P@1of2"]["tests"]["units"]])
        self.assertEqual(3, self.made()["t/P"]["tests"]["run"])
        there = [hashlib.sha256(x).hexdigest() for x in (b"A\n", b"B\n")]
        self.assertEqual([True, False], [os.path.exists(f"{self.home}/two/store/blob/{h[:2]}/{h}") for h in there])

    def test_a_step_that_measures_time_never_goes_away(self):
        """Nobody at home can see what runs beside it there."""
        self.slow(0, SLOW.split("\n\n")[0] + '\nclass = "timing"\nneeds = ["big"]\n', '"slow1"')
        self.helper("two", "all", "--has", "big")
        self.home_run(want=3)
        self.assertIn("this machine does not offer big", self.said("one"))
        self.assertEqual(0, self.ran(1))


if __name__ == "__main__":
    unittest.main()

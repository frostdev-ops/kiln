# SPDX-License-Identifier: MIT
"""Helpers: machines that take steps of a run and may vanish at any time."""
import os
import signal
import subprocess
import threading
import time
import unittest
from types import SimpleNamespace

import work
from tests.made_up_door import SLOW, Several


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

    def do(self, **more):
        return {"n": "1", "step": "slow1", "key": "0" * 64, "cores": 1, "ram_gb": 0.25, "deps": {}, **more}

    def test_a_helper_writes_nothing_that_it_was_not_to_get(self):
        """The machine that signs is a helper too, and what it is asked comes from a rented one."""
        import hashlib

        import formats
        self.slow(1)
        said, forward = [], self.door._mail
        self.door._mail = lambda name, p, m: said.append(m) if "refused" in m or "ended" in m else forward(name, p, m)
        self.helper("two")
        self.until(lambda: os.path.exists(f"{self.box('two')}/pipe") and "helps with" in self.said("two"), "the helper")
        sha = hashlib.sha256(b"x").hexdigest()
        self.bucket.objects[f"blob/{sha}"] = b"x"

        def dep(path="bin/prog", digest=None, sha256=sha):
            o = [{"path": path, "mode": "755", "sha256": sha256, "size": 1}]
            return {"prog": {"digest": digest or formats.outputs_digest(o), "outputs": o}}
        bad = ((self.do(deps=dep("../../../../../../escaped")), "cannot be right"), (self.do(deps=dep(f"{self.home}/escaped")), "cannot be right"),
               (self.do(deps=dep(digest="1" * 64)), "their digest is another one"), (self.do(), "it needs prog here"), (self.do(deps=dep()), "its key is"),
               (self.do(step="../x"), "no step ../x"), (self.do(cores=99), "is asked for 99"), (self.do(ram_gb="9"), "TypeError"), (self.do(deps=[]), "it needs prog"))
        for do, why in bad:
            with self.subTest(why=why):
                said.clear()
                self.door._say(self.door.talks["two"], message={"schema": 1, "do": do})
                self.until(lambda: said, "an answer")
                self.assertIn(why, said[0]["refused"]["why"])
        for nonsense in (1, {"n": 1}, {"n": "2", "step": None}):
            self.door._say(self.door.talks["two"], message={"schema": 1, "do": nonsense})
        said.clear()
        self.door._say(self.door.talks["two"], message={"schema": 1, "do": self.do()})
        self.until(lambda: said, "it still answers")
        self.assertEqual([], [p for p in os.listdir(self.home) if "escaped" in p])

    def test_a_step_that_is_asked_for_twice(self):
        """A run that was moved asks again for what this machine does for it already: never both at once, and an effect only one time."""
        began, now, most = [], [0], [0]

        def tried(t, *_):
            began.append(t.step.name)
            now[0] += 1
            most[0] = max(most[0], now[0])
            time.sleep(0.2)
            now[0] -= 1
            return {"verdict": "PASS", "wall_s": 0.2, "message": "", "outputs": [], "log": None}
        sent = []
        machine = SimpleNamespace(cls="c", name="m", offers=lambda n: True)
        engine = SimpleNamespace(machine=machine, cores=2, ram_gb=2, tried=tried, stop=threading.Event())
        line = SimpleNamespace(post=SimpleNamespace(send=lambda **m: sent.append(m)))
        steps = [SimpleNamespace(name="sign", kind="effect", needs=[]), SimpleNamespace(name="check", kind="check", needs=[])]
        w = work.Worker(engine, line, None, steps, {"effect", "check"}, say=lambda _: None)
        w._refuse, w._sent = lambda *_: "", lambda _: True
        asked = [threading.Thread(target=w._one, args=({"n": f"{s.name}{i}", "step": s.name, "key": "0" * 64, "cores": 1, "ram_gb": 1},)) for s in steps for i in range(2)]
        for t in asked:
            t.start()
        for t in asked:
            t.join()
        self.assertEqual(["check", "check", "sign"], sorted(began))
        self.assertEqual(2, most[0], "one of each, side by side")
        self.assertEqual({"sign0", "sign1", "check0", "check1"}, {m["ended"]["n"] for m in sent})

    def test_a_helper_whose_answers_cannot_be_right(self):
        """Its step runs here, and the run goes on."""
        import formats
        out = [{"path": "../../x", "mode": "644", "sha256": "0" * 64, "size": 1}]
        good = {"verdict": "PASS", "exit": 0, "began": formats.now(), "wall_s": 1.0, "cpu_s": 1.0, "peak_mb": 1, "ram_gb": 1.0, "view": "declared", "message": "",
                "log": None, "outputs": [], "report": {}, "why": "exit", "machine": "liar", "class": "x"}
        for n, (tried, word) in enumerate((({**good, "outputs": out}, "output {'path': '../../x'"), ({**good, "exit": 1}, "PASS with exit 1"), ({**good, "wall_s": "1"}, "wall_s"),
                                           ({**good, "report": {"tests": 5}}, "tests must be"), (7, "not a JSON object"), ({"verdict": "PASS"}, "exit, began"),
                                           ({**good, "outputs": [{**out[0], "path": "extra"}]}, "its out does not name: extra"))):
            with self.subTest(word=word):
                if not n:
                    self.slow(2)
                m = f"m{n}"
                self.door.connect("", self.box(m))
                tell = lambda **more: self.door._say(self.door.talks[""], message={"schema": 1, "from": "liar", **more})
                self.door.lie = lambda said: tell(ended={"n": said["do"]["n"], "tried": tried}) if "do" in said else None
                p = self.home_run(machine=m, connect=False, wait=False)
                self.until(lambda: any(e["ev"] == "start" for e in self.lines(m)), "the first step")
                tell(beat={"id": "1", "class": "x", "cores": "many", "ram_gb": 8, "kinds": ["check"], "offers": []})
                tell(beat={"id": "1", "class": "x", "cores": 8, "ram_gb": 8, "kinds": ["check"], "offers": []})
                self.ended(p, m)
                for text in (word, "did not get here", "says that it has 'many' cores"):
                    self.assertIn(text, self.said(m))
                self.assertNotIn("Traceback", self.said(m))
                self.assertLessEqual({r["machine"] for r in self.made(m).values()}, {m, "m0"}, "header and prog are the first machine's")
                self.door.cut("")

    def test_a_helper_that_is_being_ended_says_nothing_red(self):
        """Its job ends: the step gets its signal a moment before the helper does."""
        self.slow(6)
        h = self.helper("two")
        p = self.home_run(wait=False)
        self.until(lambda: self.ran(1) + self.ran(2) == 2, "both slow steps")
        step = next(s for s, m in self.where().items() if m == "two")
        with open(f"{self.home}/ran-{step[-1]}", encoding="utf-8") as f:
            os.kill(int(f.read()), signal.SIGTERM)
        time.sleep(0.7)
        h.terminate()
        self.ended(h, "two", 5)
        self.ended(p, "one")
        self.assertEqual([], [e for e in self.lines() if e["ev"] == "again"])
        self.assertEqual([], self.made()[step]["tries"])

    def test_a_build_goes_to_a_helper_and_its_result_to_everybody(self):
        self.slow(1, SLOW.replace('kind = "check"', 'kind = "build"\nout = ["said"]'))
        self.write("run/slow.sh", '#!/bin/sh -e\nsleep 2\n"$PIPE_DEP/prog/bin/prog" >"$PIPE_OUT/said"\n')
        self.commit()
        self.helper("two")
        self.home_run()
        self.assertIn("two", self.where().values())
        self.assertLessEqual({"slow1", "slow2"}, {n.split("/")[1] for n in self.bucket.objects if n.startswith("rec/")})


if __name__ == "__main__":
    unittest.main()

# SPDX-License-Identifier: MIT
"""The whole way with the fake server: every verdict, second tries, crashes, hangs, and that nothing is ever left running."""
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import threading
import time
import unittest

import world
from world import HITS, STAMP, plain, put
import formats
from lab import run as runner, server as servers

SHORT = HITS.replace("within_s = 5", "within_s = 0.6")


class Runs(world.World):
    def tearDown(self):
        self.assertEqual(self.left_behind(), [])
        self.assertEqual([str(p) for p in self.runs.glob("lab-*/*/try-*/lab")], [])  # the servers' folders are gone, the evidence stays
        formats_ok = [formats.check_result({k: v for k, v in r.items() if k != "message"}) for r in getattr(self, "found", [])]
        self.assertEqual(len(formats_ok), len(getattr(self, "found", [])))

    def lab(self, text, *args, script=None, mods=None, **fake):
        self.scenario(text, script, mods, **fake)
        return self.run_lab(*args)

    # ---- the six verdicts ----
    def test_pass(self):
        r, said = self.lab(HITS)
        self.assertEqual((r["verdict"], r["exit"], r["tries"]), ("PASS", 0, []), said)
        self.assertEqual([f["ok"] for f in r["facts"] + r["controls"]], [True] * 3)
        self.assertEqual(r["tests"]["run"], 3)
        self.assertEqual(set(r["parts"]), {"game", "wine", "prefix", "runtime", "labmods/lab-agent"})
        self.assertGreater(r["health"]["starts"][0]["up_s"], 0)
        self.assertGreater(r["peak_mb"], 0)
        e = Path(r["evidence"])
        self.assertTrue(all((e / x).is_file() for x in ("record.json", "boot-1/kiln.log", "boot-1/game.log", "boot-1/events.jsonl", "boot-1/capabilities.json",
                                                        "scenario/scenario.toml")))
        hit = next(x for x in json.loads((e / "record.json").read_text())["events"] if x["event"] == "hit.done")
        self.assertTrue(hit["step"] and hit["start"] == 1 and hit["from"] == "agent")

    def test_fail_twice(self):
        r, said = self.lab(SHORT, lose=1)
        self.assertEqual((r["verdict"], r["exit"], [t["verdict"] for t in r["tries"]]), ("FAIL", 1, ["FAIL"]), said)
        self.assertIn("three blows hit three times", r["message"])
        self.assertEqual((r["findings"][0]["file"], r["findings"][0]["test"]), ("labs/combat.hits/scenario.toml", "three blows hit three times"))
        self.assertIn("[[fact]]", (self.repo / r["findings"][0]["file"]).read_text().splitlines()[r["findings"][0]["line"] - 1])

    def test_red_and_then_green_is_no_green(self):
        r, said = self.lab(SHORT, lose=1, flaky=str(self.tmp / "once"))
        self.assertEqual((r["verdict"], r["exit"], r["tries"][0]["verdict"]), ("UNSURE", 2, "FAIL"), said)
        self.assertIn("hits(dummy)", r["message"])

    def test_once_leaves_the_second_try_to_the_caller(self):
        r, _ = self.lab(SHORT, "--once", lose=1)
        self.assertEqual((r["verdict"], r["tries"]), ("FAIL", []))

    def test_a_control_that_does_not_hold(self):
        r, said = self.lab(SHORT, never=True)
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("three blows were made", r["message"])

    def test_broken(self):
        r, said = self.lab(HITS, refuses=["swing"])
        self.assertEqual((r["verdict"], r["exit"], r["tries"]), ("BROKEN", 4, []), said)
        self.assertIn("swing", r["message"])

    def test_a_scenario_with_a_mistake_starts_nothing(self):
        self.scenario(HITS.replace("times = 3", "tims = 3"))
        code, said = self.pipe("run")
        self.assertEqual((code, self.runs.exists()), (4, False), said)
        self.assertIn("tims", said)

    def test_stopped(self):
        self.scenario(HITS.replace("[[fact]]", '[[step]]\ndo = "pause"\nseconds = 15\nwhy = "to be stopped"\n[[fact]]', 1))
        p, log = self.process("run")
        self.until(lambda: "swing" in self.record_of_events(), "the blows")
        p.send_signal(signal.SIGINT)
        self.assertEqual(p.wait(20), 5, log.read_text())
        r = self.result()
        self.assertEqual((r["verdict"], r["tries"]), ("STOPPED", []))

    # ---- INFRA ----
    def test_a_changed_byte_in_a_part_is_seen_before_the_start(self):
        exe = self.store / "part/game/1000/files/enshrouded_server.kfc"
        os.chmod(exe, 0o644)
        with open(exe, "r+b") as f:
            f.write(b"T")
        r, said = self.lab(HITS)
        self.assertEqual((r["verdict"], r["exit"]), ("INFRA", 3), said)
        self.assertIn("enshrouded_server.kfc has changed", r["message"])
        self.assertIn("before the start", r["message"])
        self.assertFalse((Path(r["evidence"]) / "boot-1").exists())  # nothing was started
        self.assertEqual(r["health"].get("starts"), None)

    def test_a_write_through_a_link_is_seen_after_the_stop(self):
        r, said = self.lab(HITS, writes="steam_api64.dll")
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("steam_api64.dll", r["message"])
        self.assertIn("after the stop", r["message"])

    def test_the_wrong_kiln_is_a_mix_up(self):
        r, said = self.lab(HITS, stamp="Kiln 0.1.9")
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn(STAMP, r["message"])

    def test_a_server_that_does_not_say_what_it_is(self):
        r, said = self.lab(HITS, stamp="Something else")
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("nobody can say what ran", r["message"])

    def test_killed_from_outside(self):
        r, said = self.lab(HITS, killed="swing")
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertLess(r["wall_s"], 10)

    def test_a_port_that_cannot_be_opened(self):
        r, said = self.lab(HITS, port_taken=True)
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("port", r["message"])

    def test_a_missing_part(self):
        self.pipe("part", "drop", "prefix/p1")
        self.scenario(HITS)
        code, said = self.pipe("run")
        self.assertEqual(code, 3)
        self.assertIn("prefix", said)

    def test_bots_need_the_lab_tools(self):
        put(self.tmp / "plain/dinput8.dll", "kiln\n")
        put(self.tmp / "plain/kiln/kiln.json", "{}")
        r, said = self.lab(HITS, "--runtime", str(self.tmp / "plain"))
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("kiln-labbot.dll", r["message"])
        put(self.tmp / "tools/kiln/services/kiln-labbot.dll", "lab only\n")
        self.assertEqual(self.pipe("part", "add", "tools/t1", self.tmp / "tools")[0], 0)
        code, said = self.pipe("run", "--runtime", self.tmp / "plain", "--tools", "t1")
        self.assertEqual(code, 0, said)

    # ---- a server that misbehaves ----
    def test_a_crash_without_a_reference_is_unsure(self):
        r, said = self.lab(HITS, die=["swing", 139])
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("step 2 (swing)", r["message"])
        self.assertIn("reference", r["message"])
        self.assertTrue((Path(r["evidence"]) / "boot-1/kiln.log").is_file())

    def test_a_reference_start_decides(self):
        """The place where the reference start comes in: here a function that says what it would have found."""
        folder = self.scenario(HITS, die=["start", 1])
        for said, want in (("up", "FAIL"), ("old", "UNSURE"), ("bare", "INFRA")):
            setup, known, found = self.setup_of(folder, reference=lambda s, record, said=said: said)
            _, results = runner.run_all(found, setup, known, once=True)
            self.assertEqual(results[0]["verdict"], want)

    def test_a_hang(self):
        began = time.monotonic()
        r, said = self.lab(HITS.replace("limit_s = 20", "limit_s = 3"), hang="swing")
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertLess(time.monotonic() - began, 40)

    def test_a_server_that_never_comes_up(self):
        r, said = self.lab(HITS, boot_s=30)
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("mods.done", r["message"])

    def test_a_server_that_does_not_stop(self):
        folder = self.scenario(HITS, deaf=True)
        setup, known, found = self.setup_of(folder, grace_s=0.5)
        _, (r,) = runner.run_all(found, setup, known)
        self.assertEqual(r["verdict"], "UNSURE")
        self.assertIn("did not stop", r["message"])

    def test_what_a_server_leaves_behind_is_ended(self):
        r, said = self.lab(HITS, child=True)
        self.assertEqual(r["verdict"], "PASS", said)  # tearDown looks for the process

    def test_a_fault_is_a_fact_of_every_scenario(self):
        r, said = self.lab(HITS, "--once", fault=True)
        self.assertEqual(r["verdict"], "FAIL", said)
        self.assertIn("faulted (0xC0000005)", r["message"])
        self.scenario(HITS.replace("limit_s = 20", 'limit_s = 20\nfaults = "this lab makes one"'), fault=True)
        self.assertEqual(self.pipe("run", "--once")[0], 0)

    def test_a_mod_that_does_not_load(self):
        r, said = self.lab(HITS, without_mod="lab-agent")
        self.assertEqual(r["verdict"], "BROKEN", said)
        self.assertIn("a member that is not there", r["message"])

    def test_a_silent_agent(self):
        r, said = self.lab(HITS, silent=True)
        self.assertEqual(r["verdict"], "BROKEN", said)
        self.assertIn("writes no events", r["message"])

    def test_a_row_that_is_off(self):
        r, said = self.lab(HITS, row_off="kiln.labbot")
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("switched off", r["message"])

    def test_a_step_that_cannot_be_done(self):
        r, said = self.lab(HITS.replace("Animal_Test_Dummy", "Wrong_Template"))
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("step 1 (spawn)", r["message"])

    def test_a_slow_server(self):
        steady = HITS.replace("limit_s = 20", 'limit_s = 20\nneeds = ["steady"]').replace(
            "[[fact]]", '[[step]]\ndo = "pause"\nseconds = 5.5\nwhy = "steps are counted"\n[[fact]]', 1)
        r, said = self.lab(steady, rate=40)
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("40", r["message"])
        self.assertAlmostEqual(r["health"]["steps_per_s"], 40, delta=2)

    # ---- without an agent ----
    def test_labbot_test_alone(self):
        r, said = self.lab(HITS.split("[[step]]")[0].replace("lab-agent", "labbot-test") + '''
[[step]]
who = "A"
do = "give"
item = "Consumable_Bandage_T1"
count = 2
[[step]]
who = "A"
do = "inventory"
as = "bag"
[[step]]
who = "A"
do = "command"
line = "lab hello"
until = { line = "SAID", within_s = 5 }
[[step]]
who = "A"
do = "leave"
until = { event = "bot.left", within_s = 5 }
[[fact]]
id = "it has two bandages"
expect = "item_count(bag, \\"Consumable_Bandage_T1\\") == 2 and said(\\"lab hello\\") == 1 and count(\\"bot.left\\", \\"who == 'A'\\") == 1"
''')
        self.assertEqual(r["verdict"], "PASS", said)

    # ---- several starts ----
    def test_a_restart_keeps_the_world_and_can_go_back(self):
        text = '''
schema = 1
id      = "world.back"
about = "The world of an earlier start"
level = "server"
touches = ["native/**"]
limit_s = 30
[server]
new = true
mods = ["lab-agent", "probe", "extra"]
[[player]]
name = "A"
kind = "bot"
[[step]]
who = "A"
do = "command"
line = "lab note one"
[[step]]
do = "restart"
[[step]]
who = "A"
do = "command"
line = "lab note two"
[[step]]
do = "restart"
without = ["extra"]
back_to = 1
config = { "kiln/data/task.json" = { word = "look" } }
[[step]]
do = "probe"
mod = "probe"
within_s = 5
[[fact]]
id = "each start sees the world it should"
expect = 'first(lines("probe", "WORLD", 2)).note == "one" and first(lines("probe", "WORLD", 3)).note == "one"'
[[fact]]
id = "the task reaches the third start"
expect = 'first(lines("probe", "WORLD", 1)).task == none and first(lines("probe", "WORLD", 3)).task.word == "look"'
[[fact]]
id = "the extra mod is out in the third"
expect = 'said("extra", 1) >= 1 and count("mods.done", "start == 3 and loaded == 2") == 1'
[[control]]
id = "the player was there three times"
expect = 'count("bot.spawned", "start >= 1") == 3 and world(3).revision == world(2).revision'
'''
        r, said = self.lab(text, mods={"probe": "probe: WORLD NOTE\nprobe: DONE\n", "extra": "hello\n"})
        self.assertEqual(r["verdict"], "PASS", said)
        self.assertEqual(len(r["health"]["starts"]), 3)

    def test_a_probe_that_fails(self):
        r, said = self.lab(plain(mods=["probe"]).replace('do = "mark"\nname = "here"', 'do = "probe"\nmod = "probe"\nwithin_s = 5'), mods={"probe": "FAILED no dog within 8 m\n"})
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("no dog within 8 m", r["message"])

    # ---- steps.py ----
    def test_own_steps_and_functions(self):
        script = '''
def three(lab, who, at):
    """Three single blows."""
    for _ in range(3):
        lab.do("swing", who.name, at=at)
        lab.wait(event="swing.done", within_s=5)
    return {"asked": 3}

def twice(record, x):
    return 2 * x
'''
        text = HITS.replace('do  = "swing"\nat  = "dummy"\ntimes = 3\nuntil = { event = "swing.done", count = 3, within_s = 5 }', 'do = "three"\nat = "dummy"\nas = "made"')
        text = text.replace('"hits(dummy) == 3"', '"twice(hits(dummy)) == 2 * made.asked"')
        r, said = self.lab(text, script=script)
        self.assertEqual(r["verdict"], "PASS", said)
        self.scenario(text, script.replace("range(3)", "range(int('x'))"))
        code, said = self.pipe("run")
        self.assertEqual(code, 4)
        self.assertRegex(said, r"ValueError.*steps\.py:4")

    # ---- judging again ----
    def test_evidence_can_be_judged_again(self):
        r, _ = self.lab(SHORT, "--once", lose=1)
        code, said = self.pipe("judge", r["evidence"])
        self.assertEqual((code, "hits(dummy)" in said), (1, True), said)
        other = put(self.tmp / "other/combat.hits/scenario.toml", SHORT.replace("hits(dummy) == 3", "hits(dummy) == 2")).parent
        self.assertEqual(self.pipe("judge", r["evidence"], "--with", other)[0], 0)
        self.assertEqual(self.pipe("judge", self.tmp)[0], 4)

    # ---- several at once, and other runners ----
    def test_side_by_side(self):
        for n in range(3):
            self.scenario(HITS.replace("combat.hits", f"combat.hits{n}"))
        self.scenario(SHORT.replace("combat.hits", "combat.red"), lose=1)
        self.run_lab("--side", "4")
        by = {r["step"]: r for r in self.found}
        self.assertEqual([by[f"lab/combat.hits{n}"]["verdict"] for n in range(3)], ["PASS"] * 3)
        self.assertEqual((by["lab/combat.red"]["verdict"], len(by["lab/combat.red"]["tries"])), ("FAIL", 1))

    def test_a_slot_that_is_taken_is_waited_for(self):
        folder = self.scenario(HITS)
        room = servers.Room(self.runs / ".room", slots=1)
        asked = threading.Event()
        took = []

        def other():
            with room.slot(lambda text: None, lambda: False):
                asked.set()
                time.sleep(1)
                took.append(time.monotonic())
        t = threading.Thread(target=other)
        t.start()
        asked.wait()
        setup, known, found = self.setup_of(folder, room=room)
        _, (r,) = runner.run_all(found, setup, known)
        t.join()
        self.assertEqual(r["verdict"], "PASS")

    def test_a_killed_runner_leaves_no_server(self):
        self.scenario(HITS.replace("[[fact]]", '[[step]]\ndo = "pause"\nseconds = 15\nwhy = "to be killed"\n[[fact]]', 1))
        p, _ = self.process("run")
        self.until(lambda: "swing" in self.record_of_events(), "the blows")
        self.assertTrue(any("enshrouded" in x for x in self.left_behind()))
        p.kill()
        p.wait()
        self.until(lambda: not self.left_behind(), "the end of its server")
        self.assertTrue(list(self.runs.glob("lab-*/*/try-*/lab")))
        self.scenario(plain())
        code, said = self.pipe("run", "plain.start")
        self.assertEqual(code, 0, said)  # tearDown sees that this run took the folder away

    # ---- as a step of the engine ----
    def test_the_report_for_the_engine(self):
        self.scenario(SHORT, lose=1)
        os.environ["PIPE_REPORT"] = str(self.tmp / "report.json")
        try:
            code, said = self.pipe("run", "combat.hits")
        finally:
            del os.environ["PIPE_REPORT"]
        got = formats.read_report(str(self.tmp / "report.json"))
        self.assertEqual((code, got["verdict"], [f["ok"] for f in got["facts"]]), (1, "FAIL", [False, True]), said)
        self.assertEqual(len(list(self.runs.glob("lab-*/*/try-*"))), 1)  # the second try is the engine's
        self.assertTrue(Path(got["evidence"]).is_dir())

    # ---- helpers ----
    def setup_of(self, folder, **kw):
        import keys
        from lab import scenario as scenarios
        known = scenarios.Known(self.repo, [self.repo / "labs"])
        s, problems = scenarios.load(folder, self.repo, known)
        self.assertEqual([str(p) for p in problems if p.level == "wrong"], [])
        scratch = self.tmp / "scratch"
        scratch.mkdir(exist_ok=True)
        setup = runner.Setup(self.repo, keys.Tree.of(str(self.repo), str(scratch)), self.store, self.runs, lambda text: None, **kw)
        for kind in ("game", "wine", "prefix", "runtime"):
            setup.choose(kind)
        return setup, known, [s]

    def process(self, *args):
        """`pipe lab ...` as a process of its own."""
        log = self.tmp / "said.txt"
        with open(log, "w") as f:
            p = subprocess.Popen([sys.executable, "-I", str(world.PIPE / "lab"), *args], cwd=self.repo, stdin=subprocess.DEVNULL, stdout=f, stderr=f)
        self.addCleanup(lambda: p.poll() is None and p.kill())
        return p, log

    def record_of_events(self):
        return "".join(p.read_text() for p in self.runs.glob("lab-*/*/try-*/lab/server/kiln/data/lab-agent/events.jsonl"))

    def result(self):
        return json.loads(next(self.runs.glob("lab-*/*/result.json")).read_text())

    def until(self, what, name, seconds=15):
        end = time.monotonic() + seconds
        while not what():
            self.assertLess(time.monotonic(), end, f"waited in vain for {name}")
            time.sleep(0.05)


if __name__ == "__main__":
    unittest.main()

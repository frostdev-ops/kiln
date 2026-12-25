# SPDX-License-Identifier: MIT
"""A server that crashes, hangs, never starts or never stops, and the runs without an agent: each has its verdict."""
from pathlib import Path
import time
import unittest

import world
from world import HITS
from lab import run as runner


class Faults(world.Running):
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
        for said, want, words in (("up", "FAIL", "The last release starts here"), ("old", "UNSURE", "in the last release too"), ("bare", "INFRA", "without Kiln")):
            setup, known, found = self.setup_of(folder, reference=lambda s, record, said=said: said)
            _, results = runner.run_all(found, setup, known, once=True)
            self.assertEqual(results[0]["verdict"], want)
            self.assertIn(words, results[0]["message"])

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


if __name__ == "__main__":
    unittest.main()

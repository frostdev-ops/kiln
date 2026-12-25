# SPDX-License-Identifier: MIT
"""The whole way with the fake server: every verdict, second tries, judging again, and what the engine is told."""
import json
import os
from pathlib import Path
import signal
import unittest

import world
from world import HITS, SHORT, STAMP, plain, put
import formats


class Runs(world.Running):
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

    # ---- judging again ----
    def test_evidence_can_be_judged_again(self):
        r, _ = self.lab(SHORT, "--once", lose=1)
        code, said = self.pipe("judge", r["evidence"])
        self.assertEqual((code, "hits(dummy)" in said), (1, True), said)
        other = put(self.tmp / "other/combat.hits/scenario.toml", SHORT.replace("hits(dummy) == 3", "hits(dummy) == 2")).parent
        self.assertEqual(self.pipe("judge", r["evidence"], "--with", other)[0], 0)
        self.assertEqual(self.pipe("judge", self.tmp)[0], 4)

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


if __name__ == "__main__":
    unittest.main()

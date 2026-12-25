# SPDX-License-Identifier: MIT
"""combat.weapon-hits, the scenario that guards the releases, on the stand-in server: red for each way in which a listener costs hits, and
never red when the bot or the lab's own mod did not do its part."""
import json
import re
import unittest

import world

HOME = "labs/combat.weapon-hits"


class WeaponHits(world.Running):
    def play(self, verdict, words="", controls=True, **fake):
        text = (world.REPO / HOME / "scenario.toml").read_text(encoding="utf-8")
        for x in re.search(r"touches = \[(.*)\]", text)[1].split(","):
            world.put(self.repo / x.strip(' "').replace("/**", "/x.txt"), "x")
        world.put(self.repo / "native/names.cpp", " ".join(f'"{x}"' for x in re.search(r"rows = \[(.*)\]", text)[1].replace('"', "").split(", ")))
        world.put(self.repo / "mods/tests/hit-listener/kiln.mod.json", json.dumps(dict(id="hit-listener", version="1.0.0")))
        world.git(self.repo, "add", "-A")
        # the stand-in strikes in 30 ms, so the waits in vain may be a tenth of what a real server needs
        script = re.sub(r"within_s=(\d+)", lambda m: f"within_s={int(m[1]) / 10:g}", (world.REPO / HOME / "steps.py").read_text(encoding="utf-8"))
        self.scenario(text, script, **fake)
        r, said = self.run_lab("--once")
        self.assertEqual(r["verdict"], verdict, said)
        self.assertIn(words, r["message"])
        if controls:
            self.assertEqual([c["id"] for c in r["controls"] if c["ok"] is not True], [], said)
        return r

    def test_healthy(self):
        self.play("PASS")

    def test_hits_are_lost_beside_a_listener(self):
        r = self.play("FAIL", "hits of 2 blows", listener="loses")
        self.assertEqual([f["ok"] for f in r["facts"]], [False] * 6 + [True])

    def test_the_listener_hears_none(self):
        self.play("FAIL", "0 heard by the mod", listener="nothing")

    def test_the_bot_strikes_only_without_a_listener(self):
        """The game began no blow, so nobody knows whether it would have landed."""
        self.play("UNSURE", "the game began 0 of 2 blows (the bot sits)", listener="sits")

    def test_the_bot_never_strikes(self):
        self.play("UNSURE", "a control does not hold", controls=False, never=True)

    def test_the_listener_does_not_answer(self):
        self.play("UNSURE", "hit-listener.listening came 0 times", controls=False, listener="dead")

    def test_no_mod_has_the_command(self):
        """As with a release that was built before the mod: the lab is wrong, not Kiln."""
        self.play("BROKEN", "no mod of this lab has the command /listen", controls=False, order="lab-agent, hit-listener", without_command=True)


if __name__ == "__main__":
    unittest.main()

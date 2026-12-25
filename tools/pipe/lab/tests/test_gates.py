# SPDX-License-Identifier: MIT
"""The gates about starts, saves and storages on the stand-in server: green when nothing is wrong, red for each fault they are there to find, and
never red when the lab's own mod did not do its part."""
import json
import re
import unittest

import world

# gate -> case -> (what goes wrong in this Kiln; `last`: in the last release, `both`: in both; the verdict, words of its message)
CASES = {
    "gate-start": {
        "healthy": ({}, "PASS", "4 facts hold"),
        "a-row-is-gone": (dict(row_off="combat.hits"), "FAIL", "combat.hits is unavailable: switched off"),
        "the-last-one-has-no-row-either": (dict(both=dict(row_off="combat.hits")), "PASS", ""),
        "the-game-is-unknown": (dict(idle="this build of the game is unknown"), "FAIL", "safe idle: this build of the game is unknown"),
        "an-error-line": (dict(errors=["hook 3 is off at 0x12ab"]), "FAIL", "hook 3 is off at 0x12ab"),
        "both-write-it": (dict(errors=["hook 3 is off at 0x12ab"], last=dict(errors=["hook 4 is off at 0x99"])), "PASS", ""),
        "the-last-one-does-not-boot": (dict(last=dict(idle="too old")), "UNSURE", "a control does not hold"),
    },
    "gate-stop": {
        "healthy": ({}, "PASS", "8 facts hold"),
        "a-save-is-empty": (dict(keeper="back"), "FAIL", "after a kill the chest is as in the last save"),
        "the-save-at-a-stop-is-old": (dict(keeper="late"), "FAIL", "after a stop the chest is as it was"),
        "a-chest-is-empty": (dict(keeper="empty"), "FAIL", "after a kill the chest is as in the last save"),
        "one-item-less": (dict(keeper="crooked"), "FAIL", "after a kill the extra storage is as in the last save"),
        "a-stop-ends-badly": (dict(exit=5), "FAIL", "a server that is asked to stop ends with code 0"),
        "the-mod-cannot": (dict(keeper="fails"), "UNSURE", "there is no room for it"),
    },
    "gate-old-save": {
        "healthy": ({}, "PASS", "6 facts hold"),
        "no-way-back": (dict(keeper="new_form"), "FAIL", "the last release has what this one saved"),
        "the-old-chest-is-empty": (dict(keeper="empty"), "FAIL", "this release has what the last one saved"),
        "an-error-line": (dict(errors=["a chest is unreadable"]), "FAIL", "this release writes no error line about them"),
    },
    "gate-update": {
        "healthy": ({}, "PASS", "6 facts hold"),
        "the-chest-is-empty": (dict(keeper="empty"), "FAIL", "the chest and the extra storage are as before"),
        "a-file-of-the-last-one-is-in-the-way": (dict(chokes_on="kiln/services/only-last.dll"), "FAIL", "no mod fails beside the files of the last release"),
    },
    "gate-storage": {
        "healthy": ({}, "PASS", "8 facts hold"),
        "as-33.32": (dict(keeper="forgets"), "FAIL", "what only the first server knew of is set aside there and not lost"),
        "it-is-there-twice": (dict(keeper="doubles"), "FAIL", "is in 2 places"),
        "the-newer-copy-is-ignored": (dict(keeper="old"), "FAIL", "the other server gets what the player's copy has"),
        "nobody-says-so": (dict(keeper="silent"), "FAIL", "the player is told about it"),
        "the-chest-is-empty": (dict(keeper="empty"), "FAIL", "the world of the first server and its chest are as they were"),
    },
}


class Gates(world.Running):
    def gate(self, name):
        """All cases of one gate in one run, side by side: each is the scenario under a name of its own, with its own trouble."""
        text = (world.REPO / "labs" / name / "scenario.toml").read_text(encoding="utf-8")
        for x in re.search(r"touches = \[(.*)\]", text)[1].split(","):
            world.put(self.repo / x.strip(' "').replace("/**", "/x.txt"), "x")
        rows = re.search(r"rows = \[(.*)\]", text)
        world.put(self.repo / "native/names.cpp", " ".join(f'"{x}"' for x in rows[1].replace('"', "").split(", ")) if rows else "")
        world.put(self.repo / "mods/tests/gate-keeper/kiln.mod.json", json.dumps(dict(id="gate-keeper", version="1.0.0")))
        world.git(self.repo, "add", "-A")
        script = world.REPO / "labs" / name / "steps.py"
        # the stand-in is quick, so what a real server needs seconds for is over in a tenth of that
        script = re.sub(r"(QUIET_S = )([\d.]+)", lambda m: f"{m[1]}{float(m[2]) / 10:g}", script.read_text(encoding="utf-8")) if script.is_file() else None
        for case, (wrong, *_) in CASES[name].items():
            both, last = wrong.get("both", {}), wrong.get("last", {})
            this = {k: v for k, v in wrong.items() if k not in ("both", "last")}
            self.scenario(text.replace(f'"{name}"', f'"x.{case}"', 1), script, builds=dict(this=this, last=last), **both)
        last = self.kiln("last", "Kiln 0.2.0-fake+20251201.1234567", build="last")
        world.put(last / "kiln/services/only-last.dll", "a service that this Kiln has no more")
        self.run_lab("--once", "--runtime", self.kiln("this", build="this"), "--last", last)
        got = {r["step"].removeprefix("lab/x."): r for r in self.found}
        self.assertEqual(set(got), set(CASES[name]))
        for case, (_, verdict, words) in CASES[name].items():
            with self.subTest(case):
                self.assertEqual(got[case]["verdict"], verdict, got[case]["message"])
                self.assertIn(words, got[case]["message"])
        return got

    def test_start(self):
        self.gate("gate-start")

    def test_stop(self):
        self.gate("gate-stop")

    def test_old_save(self):
        self.gate("gate-old-save")

    def test_update(self):
        self.gate("gate-update")

    def test_storage(self):
        self.gate("gate-storage")


if __name__ == "__main__":
    unittest.main()

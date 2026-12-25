# SPDX-License-Identifier: MIT
"""Killed at 20 moments each and started again: the Nexus files and the page, tidying up and the debug symbols. Then there is exactly one new version of each file, one changelog."""
import unittest

from tests import kills
from tests.world import KINDS, World

FILE = "publish-nexus-launcher-linux"
LATE = 3   # seconds; the step waits 6 for the made-up page, 60 for the real one


class Nexus(kills.Kills):
    def test_each_step_killed_at_20_moments(self):
        self.kill("nexus")
        self.assertEqual({"launcher-linux": 1, "runtime": 1}, {k: n for k, n in self.versions().items() if n})

    def killed_at_the_post(self, step, name, when, late=0):
        """A world in which the step's POST to Nexus was the last thing: "before" it arrived, or "after" it did and nobody heard of it."""
        w = World(f"{self.tmp}/{name}", like=self.before(step))
        self.addCleanup(w.close)
        w.step(self.steps[step])
        at = max(i for i, m in enumerate(w.moments, 1) if m == f"nexus-POST {when}")
        w.take(self.before(step))
        w.late = late
        self.assertEqual("STOPPED", w.step(self.steps[step], kill_at=at)[0])
        return w

    def test_the_page_shows_a_new_version_late(self):
        w = self.killed_at_the_post(FILE, "late", "after", late=LATE)
        verdict, said, _ = w.step(self.steps[FILE])
        self.assertEqual(("PASS", 1), (verdict, self.versions(w)["launcher-linux"]), said)

    def test_nothing_was_killed_and_the_page_is_late(self):
        w = World(f"{self.tmp}/slow", like=self.before(FILE))
        self.addCleanup(w.close)
        w.late = LATE
        verdict, said, _ = w.step(self.steps[FILE])
        self.assertEqual(("PASS", 1), (verdict, self.versions(w)["launcher-linux"]), said)

    def test_the_page_shows_the_changelog_late(self):
        w = self.killed_at_the_post("publish-nexus-page", "late-changelog", "after", late=LATE)
        verdict, said, _ = w.step(self.steps["publish-nexus-page"])
        self.assertEqual(("PASS", 1), (verdict, len(w.nexus.changelogs)), said)

    def test_somebody_else_added_one_at_that_moment(self):
        """Then nobody can tell whether this release's is there: a person looks, and nothing is uploaded."""
        w = self.killed_at_the_post(FILE, "two", "before")
        self.assertEqual(0, self.versions(w)["launcher-linux"])
        next(f for f in w.nexus.files if f["name"] == KINDS["launcher-linux"][1])["versions"] += 2
        verdict, said, _ = w.step(self.steps[FILE])
        self.assertEqual(("UNSURE", 2), (verdict, self.versions(w)["launcher-linux"]), said)
        self.assertIn("somebody else added one too", said)


if __name__ == "__main__":
    unittest.main()

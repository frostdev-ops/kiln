# SPDX-License-Identifier: MIT
"""What stops a go because the outside is not what the release was prepared on. Each fault is planted in a prepared release of its own."""
import os
import unittest

from tests.prepared import Prepared
from tests.world import GITHUB, V, put, read, run


class Ground(Prepared):
    def test_the_ground_moved(self):
        w = self.world(self.ready)
        d = f"{w.base}/other"
        run("git", "clone", "-q", f"{w.base}/remote/kiln.git", d)
        put(f"{d}/somebody.txt", "else\n")
        run("git", "-C", d, "add", "-A")
        run("git", "-C", d, "commit", "-q", "-m", "somebody else's work")
        run("git", "-C", d, "push", "-q", "origin", "main")
        r = w.go(want=1)
        self.assertIn("Kiln's main moved from", r.out)
        self.nothing_public(w)
        # prepared again, the closing commit is made anew on top of both, and nothing is forced
        w.prepare()
        w.go()
        log = run("git", "-C", f"{w.base}/remote/kiln.git", "log", "--format=%s", "main")
        self.assertIn("somebody else's work", log)
        self.assertIn(f"Kiln roadmap: {V} released", log)
        self.assertNotIn("force", read(f"{w.base}/log/push"))

    def test_somebody_deployed_another_site(self):
        w = self.world(self.ready)
        put(f"{w.base}/live/releases/{'a' * 40}/.ok")
        run("ln", "-sfn", f"releases/{'a' * 40}", f"{w.base}/live/current")
        self.assertIn("what is live on the site moved", w.go(want=1).out)
        self.nothing_public(w)

    def test_the_nexus_page_was_edited(self):
        w = self.world(self.ready)
        w.nexus.description += "\nA line that somebody wrote by hand."
        r = w.go(want=1)
        self.assertIn("somebody edited the page's text", r.out)
        self.nothing_public(w)
        w.prepare()
        w.go()
        self.assertIn("A line that somebody wrote by hand.", w.nexus.description)
        self.assertIn(f"Kiln {V} is out", w.nexus.description)

    def test_the_web_server_does_not_answer(self):
        w = self.world(self.ready)
        put(f"{w.base}/ssh-down")
        self.assertIn("does not answer", w.go(want=3).out)
        os.unlink(f"{w.base}/ssh-down")
        w.go()

    def test_a_draft_from_an_earlier_try_is_found(self):
        """Two drafts of one tag, the way it happened: nothing guesses which one is right."""
        w = self.world(self.ready)
        w.gh("release", "create", f"v{V}", "--repo", GITHUB, "--draft", "--target", w.build, "--title", "by hand", "--notes", "x")
        self.assertIn("2 releases or drafts", w.go(want=1).out)
        self.nothing_public(w)

    def test_a_changed_receipt_or_checkout_is_refused(self):
        w = self.world(self.ready)
        path = f"{w.state}/{V}/{w.receipt}/in/receipt.json"
        whole = read(path)
        put(path, whole.replace('"644"', '"755"', 1))
        self.assertIn("was changed after it was written", w.go(want=4).out)
        self.assertEqual(1, w.pipe("prove", path).code)
        put(path, whole)
        self.assertEqual(0, w.pipe("prove", path).code)
        put(f"{w.kiln}/managed/Kiln.Api/Mods.cs", "another file\n")
        self.assertIn("Mods.cs differ", w.go(want=4).out)
        self.nothing_public(w)

    def test_the_folder_must_be_built_from_this_history(self):
        w = self.world(self.fresh)
        put(f"{w.kiln}/crates/kiln-manage/src/profile.rs", read(f"{w.kiln}/crates/kiln-manage/src/profile.rs") + "// more\n")
        w.commit("code after the build")
        self.assertIn("files that go into Kiln: crates/kiln-manage/src/profile.rs", w.prepare(want=4).out)


if __name__ == "__main__":
    unittest.main()

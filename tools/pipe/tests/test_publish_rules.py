# SPDX-License-Identifier: MIT
"""Nothing is forgotten, nothing private is pushed, and exceptions are data. Each fault is planted in a release of its own."""
import json
import os
import shutil
import tomllib
import types
import unittest

from tests import kills
from tests.prepared import Prepared
from tests.world import KEY, KILN, KINDS, OLD, V, put, read, run

DATA = f"docs/kiln/release-notes/{V}.toml"


class Rules(Prepared):
    def test_a_forgotten_step_is_open(self):
        w = self.world(self.ready)
        r = w.go("--only", "publish-manifests", want=2)
        self.assertIn("NOT FINISHED", r.out)
        self.assertEqual({V}, set(w.manifests().values()))
        d = w.status()
        self.assertEqual("NOT FINISHED", d["answer"])
        self.assertIn("publish-symbols", d["open"])
        self.assertIn("publish-nexus-sdk", d["open"])
        r = w.go(want=0)
        self.assertEqual([], w.status()["open"])

    def test_a_repository_without_any_data_file(self):
        """The table must load for everybody, also before a release has the first data file."""
        w = self.world(self.fresh)
        os.unlink(f"{w.kiln}/{DATA}")
        r = w.pipe("plan", f"release:{V}")
        self.assertEqual(1, r.code, r.out)
        self.assertIn("a release has one data file", r.out)
        w.commit("no release yet")
        self.assertIn(f"{DATA} does not exist", w.prepare(want=4).out)

    def test_every_step_of_the_table_belongs_to_a_target(self):
        with open(f"{KILN}/pipeline/checks/publish.toml", "rb") as f, open(f"{KILN}/pipeline/steps.toml", "rb") as g:
            table, targets = tomllib.load(f)["step"], tomllib.load(g)["target"]
        named = {s for t in ("publish-checks", "publish-ready", "publish", "publish-undo") for s in targets[t]["steps"]}
        self.assertEqual({"server-image", "publish-ask"}, set(table) - named, "a step that no target names is never run, and nobody would see it")
        # and whatever acts is killed at 20 moments by the kills_*.py; the six Nexus files share one script
        acts = {s for t in ("publish-ready", "publish", "publish-undo") for s in targets[t]["steps"] if s in table and table[s]["kind"] != "check"}
        self.assertEqual({f"publish-nexus-{k}" for k in KINDS} - set(kills.ORDER), acts - set(kills.ORDER))
        self.assertEqual(list(kills.ORDER), [n for a, b in kills.PARTS.values() for n in kills.ORDER[kills.ORDER.index(a):kills.ORDER.index(b) + 1]])
        self.assertEqual({f"kills_{p}.py" for p in kills.PARTS}, {n for n in os.listdir(os.path.dirname(__file__)) if n.startswith("kills_")})

    def test_a_red_step_stays_open_and_the_rest_goes_on(self):
        w = self.world(self.ready)
        w.private(symbols__to="/proc/nowhere")
        r = w.go(want=1)
        self.assertIn("NOT FINISHED", r.out)
        self.assertEqual(["publish-symbols"], w.status()["open"])
        w.private()
        w.go()
        self.assertEqual("FINISHED", w.status()["answer"])

    def test_a_file_that_nexus_does_not_get(self):
        w = self.world(self.fresh)
        w.data(accept="")
        text = read(f"{w.kiln}/{DATA}").replace(json.dumps(list(KINDS)), '["runtime"]')
        put(f"{w.kiln}/{DATA}", text)
        w.commit("only the runtime")
        w.prepare()
        w.go()
        self.assertEqual(["Kiln runtime"], [f["name"].split(" (")[0] for f in w.nexus.files if f["versions"] == 1])
        self.assertEqual([], w.nexus.versions)

    def test_words(self):
        w = self.world(self.fresh)
        put(f"{w.kiln}/docs/more.md", "x\n")
        w.commit("Something small\n\nmade-with: a tool")
        r = w.prepare(want=1)
        self.assertIn("matches entry 1 of words.attribution", r.out)
        self.assertNotIn("made-with", r.out)
        w.git("reset", "-q", "--hard", w.top)
        w.data(headline="Now with Secret Mod")
        w.commit("another headline")
        r = w.prepare(want=1)
        self.assertIn("matches entry 1 of words.unpublished", r.out)
        self.assertNotIn("Secret Mod", r.out)
        self.nothing_public(w)
        self.assertFalse(os.path.exists(f"{w.base}/log/push"), "something was pushed")

    def test_words_in_the_receipt(self):
        """The whole data file is in it, and it goes into the download folder and to GitHub."""
        w = self.world(self.fresh)
        w.data(accept='\n[[accept]]\ncheck = "check-sums"\nfile = "a"\nreason = "that darn file"\n')
        w.commit("an exception")
        r = w.prepare(want=1)
        self.assertIn("matches entry 1 of words.banned", r.out)
        self.assertNotIn("darn", r.out)
        self.assertFalse(os.path.exists(f"{w.base}/log/push"), "something was pushed")

    def test_the_receipt_names_no_person(self):
        w = self.world(self.fresh)
        put(f"{w.kiln}/pipeline/run/check-sums.sh", "#!/bin/sh\necho '{\"verdict\": \"UNSURE\", \"message\": \"look\"}' >\"$PIPE_REPORT\"\nexit 1\n", 0o755)
        w.commit("a check that cannot tell")
        w.prepare(want=2)
        r = w.pipe("accept", "check-sums", "--reason", "looked at it", "--by", "Some Body")
        self.assertEqual(0, r.code, r.out)
        w.prepare()
        text = read(f"{w.state}/{V}/{w.receipt}/in/receipt.json")
        self.assertNotIn("Some Body", text)
        accepted = [s["accepted"] for s in json.loads(text)["steps"] if s["accepted"]]
        self.assertEqual([{"reason": "looked at it", "by": "a person, with pipe accept"}], accepted)
        self.assertIn("a patch: the standing permission", json.loads(text)["go"])

    def test_a_file_that_was_changed_after_the_receipt(self):
        """What was checked is what goes out, or nothing does."""
        w = self.world(self.ready)
        name = f"kiln-launcher_{V}_x64-setup.exe"
        with open(f"{w.release}/windows/{name}", "ab") as f:
            f.write(b"!")
        r = w.go(want=1)
        self.assertIn(f"these are not the files that were checked: release:windows/{name}: it is another file", r.out)
        self.nothing_public(w)

    def test_an_archive_for_nexus_that_was_changed(self):
        w = self.world(self.ready)
        folder = f"{w.state}/{V}/{w.receipt}/nexus/files/runtime"
        with open(f"{folder}/{os.listdir(folder)[0]}", "ab") as f:
            f.write(b"!")
        self.assertIn("this is not prepared any more", w.go(want=1).out)
        self.nothing_public(w)
        w.prepare()
        w.go()

    def test_what_lies_for_github_was_changed(self):
        w = self.world(self.ready)
        path = f"{w.state}/{V}/{w.receipt}/github/latest.json"
        os.unlink(path)
        put(path, "{}")
        self.assertIn("latest.json is not the file that was laid out for GitHub", w.go(want=1).out)
        self.nothing_public(w)

    def test_no_channel_offers_a_file_that_nobody_can_get(self):
        w = self.world(self.ready)
        os.unlink(f"{w.web}/downloads/.new-{w.receipt}/windows/kiln-launcher_{V}_x64-setup.exe")
        r = w.go(want=1)
        self.assertIn("offers what the web server does not have", r.out)
        self.assertEqual({OLD}, set(w.manifests().values()))
        self.assertFalse(w.status()["public"])

    def test_no_channel_offers_a_file_that_github_does_not_have(self):
        w = self.world(self.ready)
        gh = read(f"{w.base}/bin/gh")
        lost = '    r["assets"] = [x for x in r["assets"] if not x["name"].endswith(".exe")]\n'
        put(f"{w.base}/bin/gh", gh.replace('elif what == "edit":\n', 'elif what == "edit":\n' + lost), 0o755)
        r = w.go(want=1)
        self.assertIn("the release on GitHub does not have that file", r.out)
        self.assertEqual({OLD}, set(w.manifests().values()))
        self.assertFalse(w.status()["public"])

    def test_asking_every_service_changes_nothing(self):
        w = self.world(self.fresh)
        def world():
            seen = kills.picture(types.SimpleNamespace(**{**vars(w), "receipt": "", "image": w.image}))
            return {k: v for k, v in seen.items() if k != "prepared"}
        before = world()
        def ask(want):
            r = w.pipe("run", "publish-ask", "--input", f"release={w.release}")
            self.assertEqual(want, r.code, r.out + w.red_logs())
            return w.pipe("log", "publish-ask").out
        said = ask(0)
        self.assertIn("questions, every answer as expected; nothing was changed", said)
        self.assertIn(f"+[center][size=5][b]Kiln {V} is out", said)
        self.assertEqual(before, world())
        # one wrong answer: it is named, and the rest is asked all the same
        shutil.rmtree(f"{w.web}/downloads/{OLD}/linux")
        said = ask(1)
        for line in ("NO   the channel manifests", f"downloads/{OLD}/linux/launcher: no bytes, not", "ok   GitHub's releases", "ok   the page on Nexus"):
            self.assertIn(line, said)
        put(f"{w.base}/gh-reads-only")
        said = ask(1)
        for line in ("NO   GitHub's releases", "this login of gh may not publish", "NO   the channel manifests", "ok   the page on Nexus"):
            self.assertIn(line, said)
        self.assertNotIn(KEY, said)

    def test_the_public_site_gets_nothing_else(self):
        w = self.world(self.fresh)
        put(f"{w.kiln}/docs/kiln/release-notes/{V}.md", f"# Kiln {V}\n\nLook at hidden-page-12.\n")
        w.commit("notes")
        r = w.prepare(want=1)
        self.assertIn("names an unlisted page (entry 1 of public.unlisted)", r.out)
        w.git("reset", "-q", "--hard", w.top)
        w.private(site__update=["echo x >plans/secret-plan.md"])
        self.assertIn("not in site.files", w.prepare(want=1).out)
        self.nothing_public(w)

    def test_an_exception_names_one_check_and_one_file(self):
        w = self.world(self.fresh)
        finding = {"verdict": "FAIL", "message": "1 file", "findings": [{"file": "linux/some.so", "message": "it needs glibc 2.39"}]}
        put(f"{w.kiln}/pipeline/run/check-sums.sh", f"#!/bin/sh\necho '{json.dumps(finding)}' >\"$PIPE_REPORT\"\nexit 1\n", 0o755)
        w.commit("a check that is red")
        self.assertIn("FAIL  SHA256SUMS matches the folder", w.prepare(want=1).out)
        self.assertIn("it needs glibc 2.39", w.pipe("log", "check-sums").out)
        r = w.pipe("accept", "check-sums", "--release", V, "--reason", "that file only runs on newer systems")
        self.assertEqual(0, r.code, r.out)
        self.assertIn('file = "linux/some.so"', read(f"{w.kiln}/{DATA}"))
        self.assertIn("in no commit", w.prepare(want=4).out)
        w.commit("an exception")
        w.prepare()
        self.assertIn("accepted  check-sums: linux/some.so: that file only runs on newer systems", w.pipe("status", V).out)
        # another file is another finding
        finding["findings"][0]["file"] = "linux/other.so"
        put(f"{w.kiln}/pipeline/run/check-sums.sh", f"#!/bin/sh\necho '{json.dumps(finding)}' >\"$PIPE_REPORT\"\nexit 1\n", 0o755)
        w.commit("red in another file")
        self.assertIn("FAIL  SHA256SUMS matches the folder", w.prepare(want=1).out)
        self.assertIn("linux/other.so", w.pipe("log", "check-sums").out)


if __name__ == "__main__":
    unittest.main()

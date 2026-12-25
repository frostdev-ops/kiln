# SPDX-License-Identifier: MIT
"""The two files of a release: the data file with everything a person decides, and the private file. And the places that name a version."""
import os
import subprocess
import sys
import tempfile
import tomllib
import unittest

from tests.made_up import PIPE

import formats
import release

KILN = os.path.dirname(os.path.dirname(PIPE))
V, API = "0.2.0-dev.33.34", "0.2.79"
GOOD = f'''schema = 1
version = "{V}"
api = "{API}"
channels = ["dev", "beta"]
headline = "One line"
hold = ""
sign_off = []
[nexus]
banner = "x"
files = ["runtime"]
'''
SIGN = '[[sign_off]]\nname = "the labs"\nfile = "ok.txt"\nmust_say = ["OK"]\n'


class DataFile(unittest.TestCase):
    def wrong(self, text, needle):
        with self.assertRaises(formats.PipeError) as e:
            release.parse_data(text, V)
        self.assertIn(needle, str(e.exception))
        self.assertIn(release.data_path(V), str(e.exception))

    def test_a_good_one(self):
        d = release.parse_data(GOOD, V)
        self.assertEqual(("", [], []), (d["summary"], d["must_say"], d["accept"]))

    def test_the_example(self):
        with open(f"{KILN}/tools/release/release.example.toml", encoding="utf-8") as f:
            text = f.read()
        d = release.parse_data(text, tomllib.loads(text)["version"])
        self.assertEqual(set(release.DATA), set(d), "the example shows every field")

    def test_every_fault_is_named(self):
        for text, needle in ((GOOD.replace("headline", "headlin"), "unknown field 'headlin'"), (GOOD.replace('headline = "One line"\n', ""), "headline is missing"),
                             (GOOD.replace('"beta"]', '"nightly"]'), "channels must be a list out of stable, dev, beta"), (GOOD.replace("One line", "x" * 161), "has 161 characters"),
                             (GOOD.replace(f'version = "{V}"', 'version = "0.2.0-dev.33.33"'), f"the file is {V}'s"), (GOOD.replace("schema = 1", "schema = 2"), "schema must be 1"),
                             (GOOD.replace('files = ["runtime"]', 'files = ["runtimes"]'), "nexus.files names 'runtimes'"), (GOOD.replace(f'"{API}"', '"79"'), "a version like"),
                             (GOOD + '[[accept]]\ncheck = "check-*"\nfile = "a"\nreason = "b"\n', "never a pattern"), (GOOD + '[[accept]]\ncheck = "a"\nreason = "b"\n', "exactly check, file and reason"),
                             (GOOD.replace("sign_off = []\n", ""), "sign_off is missing: it must be [[sign_off]] tables, or []"), (GOOD.replace("sign_off = []\n", "") + SIGN.replace("must_say", "says"), "needs exactly name"),
                             (GOOD.replace("sign_off = []\n", "") + SIGN.replace("ok.txt", "/etc/ok.txt"), "is a plain name"), (GOOD.replace("sign_off = []\n", "") + 2 * SIGN, "name the same file"),
                             (GOOD.replace("sign_off = []\n", "") + SIGN.replace('["OK"]', "[]"), "needs exactly name"), ("schema = ", "not valid TOML")):
            with self.subTest(needle):
                self.wrong(text, needle)

    def test_all_faults_at_once(self):
        with self.assertRaises(formats.PipeError) as e:
            release.parse_data("schema = 1\n", V)
        self.assertGreater(str(e.exception).count("is missing"), 4)

    def test_the_notes(self):
        def faults(notes, data=GOOD):
            files = {release.data_path(V): data, release.notes_path(V): notes}
            return " | ".join(t for _, t in release.data_faults(files.get, V))
        self.assertEqual("", faults(f"# Kiln {V}\n\nGood.\n"))
        self.assertIn("first line must be", faults("# Kiln 0.2.0-dev.33.33\n"))
        self.assertIn("placeholder", faults(f"# Kiln {V}\n<!-- write this -->\n"))
        self.assertIn("lacks 'the promise'".replace("lacks", "lack"), faults(f"# Kiln {V}\n", GOOD.replace("hold", 'must_say = ["the promise"]\nhold')))
        self.assertIn("does not exist", faults(None))
        self.assertIn("a release has one data file", " ".join(t for _, t in release.data_faults(lambda _: None, V)))


class Places(unittest.TestCase):
    """Every place that names the version or the API number, in small; each stale one must be found."""

    def setUp(self):
        refs = "agent/skills/kiln-modding/references"
        self.files = {
            f"{refs}/versions.md": f"**Current:** Kiln {V}, mod API {API}, MDK packs {V}.\n\n| dev.33.34 | {API} | x |\n",
            f"{refs}/setup.md": f'full MDK pack version: `{V}` for this release, SDK (`{API}`)\n<Project Sdk="Kiln.Sdk/{V}">\n',
            "managed/Kiln.Api/Mods.cs": f'const string ApiVersion = "{API}";', "managed/Kiln.Api/PublicAPI.Shipped.txt": f'const Kiln.Mods.ApiVersion = "{API}" -> string!',
            "managed/Kiln.Sdk/Sdk/Kiln.Version.props": f"<KilnModApiVersion>{API}</KilnModApiVersion>", "crates/kiln-manage/src/profile.rs": f'pub const KILN_API: &str = "{API}";',
            "tools/release/roadmap/roadmap.json": '{"upcoming": [{"version": "%s"}], "released": [{"version": "0.2.0-dev.33.33"}]}' % V}

    def test_all_in_order(self):
        self.assertEqual([], release.place_faults(self.files.get, V, API))

    def test_each_stale_place_is_found(self):
        for path, text in list(self.files.items()):
            with self.subTest(path):
                stale = {**self.files, path: text.replace(API, "0.2.78").replace(V, "0.2.0-dev.33.33").replace("dev.33.34", "dev.33.33")}
                self.assertIn(path, {p for p, _ in release.place_faults(stale.get, V, API)})
                self.assertIn(path, {p for p, _ in release.place_faults({**self.files, path: None}.get, V, API)})

    def test_the_one_that_stopped_a_release_at_publishing(self):
        """0.2.0-dev.33.33 was built with setup.md still naming the API number before. The check needs the commit alone, so it can say so before the build."""
        path = "agent/skills/kiln-modding/references/setup.md"
        self.files[path] = self.files[path].replace(f"(`{API}`)", "(`0.2.78`)")
        self.assertEqual([(path, f"the API number does not say {API}")], release.place_faults(self.files.get, V, API))
        with tempfile.TemporaryDirectory() as d:
            for p, text in [*self.files.items(), (release.data_path(V), GOOD), (release.data_path("0.2.0-dev.33.9"), "an older one")]:
                os.makedirs(os.path.dirname(f"{d}/{p}"), exist_ok=True)
                with open(f"{d}/{p}", "w", encoding="utf-8") as f:
                    f.write(text)
            def check():
                return subprocess.run([sys.executable, "-I", f"{PIPE}/release.py", "check", "places"], cwd=d, capture_output=True, text=True)
            r = check()
            self.assertEqual((1, f"the newest data file is {V}'s\n{path}: the API number does not say {API}\n"), (r.returncode, r.stdout))
            with open(f"{d}/{path}", "w", encoding="utf-8") as f:
                f.write(self.files[path].replace("0.2.78", API))
            self.assertEqual(0, check().returncode)

    def test_the_newest_data_file(self):
        def newest(*versions):
            return release.newest([release.data_path(v) for v in versions] + ["docs/kiln/release-notes/0.2.0-dev.99.md", "docs/kiln/release-notes/README.toml", "else/9.9.9.toml"])
        self.assertEqual("0.2.0-dev.33.34", newest("0.2.0-dev.33.9", "0.2.0-dev.33.34", "0.2.0-dev.4.1"))
        self.assertEqual("0.2.0-dev.34", newest("0.2.0-dev.33.9", "0.2.0-dev.34"))
        self.assertEqual("1.0.0", newest("1.0.0-dev.3", "1.0.0", "0.9.9"))
        self.assertEqual("1.0.1", newest("1.0.0", "1.0.1", "1.0.1-dev.8"))
        self.assertIsNone(newest())

    def test_a_similar_number_is_not_enough(self):
        stale = {k: v.replace(f"`{API}`", "`0.2.791`") for k, v in self.files.items()}
        self.assertEqual(["the API number does not say 0.2.79"], [t for _, t in release.place_faults(stale.get, V, API)])


class ImageTags(unittest.TestCase):
    def test_a_release_for_beta_alone_is_not_latest(self):
        self.assertEqual(["dev", "beta", "latest"], release.image_tags(["dev", "beta"]))
        self.assertEqual(["beta"], release.image_tags(["beta"]), "who runs latest gets no beta")
        self.assertEqual(["stable", "latest"], release.image_tags(["stable"]))


class Moved(unittest.TestCase):
    """What the release stands on outside, then and now."""

    def test_each_ground(self):
        was = {"main": "a" * 40, "site": "b" * 40, "live": "c" * 40, "public": "d" * 40, "channels": {"web-dev": "0.2.0-dev.33.33", "github-dev": "0.2.0-dev.33.33", "web-stable": ""}}
        today = release.new_york_day()
        def moved(day=today, ever_public=False, channels=None, **now):
            return release.moved(was, {**was, **now, "channels": {**was["channels"], **(channels or {})}}, V, day, ever_public)
        self.assertEqual([], moved())
        for k, name in (("main", "Kiln's main"), ("site", "the private site's main"), ("live", "what is live on the site"), ("public", "the public site's main")):
            self.assertEqual([f"{name} moved from {was[k][:12]} to {'e' * 12}"], moved(**{k: "e" * 40}))
            self.assertEqual([], moved(**{k: ""}), "blank: it is this release's own")
        self.assertEqual(["the channel manifest web-dev named 0.2.0-dev.33.33 and names 0.2.0-dev.33.40 now"], moved(channels={"web-dev": "0.2.0-dev.33.40"}))
        self.assertEqual([], moved(channels={"web-dev": V}), "this release's own")
        self.assertIn("the pages were made for 2026-01-01", moved(day="2026-01-01")[0])
        self.assertEqual([], moved(day="2026-01-01", ever_public=True))


class PrivateFile(unittest.TestCase):
    def private(self, text):
        with tempfile.NamedTemporaryFile("w", suffix=".toml", delete=False) as f:
            f.write(text)
        self.addCleanup(os.unlink, f.name)
        return release.Private(f.name)

    def test_the_example_shows_every_value(self):
        p = release.Private(f"{KILN}/tools/release/private.example.toml")
        self.assertEqual(set(release.PRIVATE), set(p.values))

    def test_the_example_is_made_up(self):
        with open(f"{KILN}/tools/release/private.example.toml", encoding="utf-8") as f:
            text = f.read()
        import re
        self.assertEqual([], [x for x in re.findall(r"[\w.-]+\.(?:com|io|org|net|dev|nexus)\b", text)])

    def test_faults(self):
        for text, needle in (("schema = 2\n", "must begin with schema = 1"), ("schema = 1\nhoste = \"x\"\n", "hoste, which nothing reads"), ("schema = 1\n[host]\nname = 5\n", "host.name must be one line"),
                             ("schema = 1\n[words]\nbanned = \"x\"\n", "words.banned must be a list"), ("schema = 1\n[words]\nbanned = [\"(\"]\n", "entry 1 of words.banned is not a pattern"),
                             ("schema = 1\nstanding_go = \"always\"\n", "standing_go can only be"), ("schema = \n", "not valid TOML")):
            with self.subTest(needle):
                with self.assertRaises(formats.PipeError) as e:
                    self.private(text)
                self.assertIn(needle, str(e.exception))

    def test_a_value_that_is_missing_says_what_it_is(self):
        with self.assertRaisesRegex(formats.PipeError, "has no host.root: its folder with downloads/"):
            self.private("schema = 1\n")["host.root"]
        with self.assertRaises(formats.PipeError) as e:
            release.Private("/nowhere/private.toml")
        self.assertEqual("INFRA", e.exception.verdict)


class Ledger(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.s = release.State(tmp.name, V)
        self.at = tmp.name

    def test_what_a_go_did(self):
        s, go = self.s, {"receipt": "a" * 64, "by": "x", "checkout": self.at, "steps": ["one", "two"]}
        s.note("receipt", receipt="a" * 64)
        s.note("ready", receipt="a" * 64)
        s.note("go", **go)
        s.note("step", receipt="a" * 64, step="one", verdict="PASS")
        self.assertEqual(["two"], s.now()["open"])
        s.note("step", receipt="a" * 64, step="two", verdict="FAIL")
        self.assertEqual(["two"], s.now()["open"])
        s.note("step", receipt="a" * 64, step="two", verdict="PASS")
        self.assertEqual([], s.now()["open"])
        s.note("receipt", receipt="b" * 64)
        n = s.now()
        self.assertEqual((None, "", ["b" * 64, "a" * 64]), (n["go"], n["ready"], [n["receipt"], n["went"]]))

    def test_the_hold_ends_where_the_manifests_begin(self):
        s = self.s
        os.makedirs(f"{self.at}/docs/kiln/release-notes")
        path = f"{self.at}/{release.data_path(V)}"
        with open(path, "w", encoding="utf-8") as f:
            f.write(GOOD)
        self.assertEqual("", s.stopped(self.at))
        s.note("hold", reason="wait", by="x")
        self.assertEqual("on hold: wait (x)", s.stopped(self.at))
        s.note("lift", by="x")
        with open(path, "w", encoding="utf-8") as f:
            f.write(GOOD.replace('hold = ""', 'hold = "not yet"'))
        self.assertEqual("on hold: not yet", s.stopped(self.at))
        os.unlink(path)
        self.assertIn("cannot be read", s.stopped(self.at))
        s.note("public", receipt="a" * 64)
        self.assertEqual("", s.stopped(self.at))
        s.note("undo", receipt="a" * 64, by="x")
        self.assertIn("takes this release back", s.stopped(self.at))

    def test_a_sign_off_is_a_file_that_says_the_right_thing(self):
        wanted, build = [{"name": "the labs", "file": "ok.txt", "must_say": ["OK by", "{commit}"]}], "0123456789abcdef"
        def lacks():
            return self.s.signs(wanted, build)[0][1]
        self.assertIn("ok.txt is not written yet; it must say 'OK by', '0123456789'", lacks())
        os.makedirs(self.s.path)
        for text, needle in (("", "does not say 'OK by', '0123456789'"), ("OK by x, build 9999999999", "does not say '0123456789'"), ("not yet: 0123456789", "does not say 'OK by'"), ("OK by x, build 0123456789", "")):
            with open(f"{self.s.path}/ok.txt", "w", encoding="utf-8") as f:
                f.write(text)
            self.assertIn(needle, lacks())
            self.assertEqual(bool(needle), bool(lacks()))
        self.assertEqual([], self.s.signs([], build))

    def test_a_torn_line_is_skipped(self):
        self.s.note("hold", reason="wait", by="x")
        with open(self.s.ledger, "ab") as f:
            f.write(b'{"schema": 1, "ev": "li')
        self.assertIn("wait", self.s.now()["held"])
        self.s.note("lift", by="x")
        self.assertEqual("", self.s.now()["held"])

    def test_which_versions_a_standing_permission_covers(self):
        for v, yes in (("0.2.0-dev.33.34", True), ("0.2.0-dev.34", False), ("1.0.0", False), ("1.0.1", True), ("1.1.0", False), ("0.2.0-dev.34.0", False)):
            self.assertEqual(yes, bool(release.PATCH.fullmatch(v)), v)


if __name__ == "__main__":
    unittest.main()

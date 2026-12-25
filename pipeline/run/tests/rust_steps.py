# SPDX-License-Identifier: MIT
"""The steps of the Rust programs (pipeline/steps.toml): what is planted in an input makes the right ones run again, and no others.

No compiler and no repository: a made-up file for every pattern the steps name, the engine's own graph and keys, and for each plant the
steps whose key is another one. A step's output counts as changed as soon as its key is: the worst case."""
import hashlib
import importlib.util
import os
import re
import subprocess
import sys
import tempfile
import tomllib
import unittest

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
KILN = os.path.dirname(os.path.dirname(RUN))
sys.path[:0] = [RUN, f"{KILN}/tools/pipe"]
import graph as graphs  # noqa: E402
import keys  # noqa: E402
from fetch import text_of  # noqa: E402,F401  (bun-packages.py needs it beside it)

SYSTEMS = ("linux", "windows")
IMAGE = "sha256:image"


def script(name):
    spec = importlib.util.spec_from_file_location(name.replace("-", "_"), f"{RUN}/{name}.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def both(*names):
    return {f"{n}-{s}" for n in names for s in SYSTEMS}


STAMPED = both("rust-stamped", "check-programs")
LIBS = {"rust-sources"} | both("rust") | STAMPED
CRATES = both("rust-deps", "rust") | STAMPED
EVERY = {"fetch-rust-crates", "rust-sources"} | CRATES

# what is planted -> the steps that must run again. A path that no step names would change nothing at all, and is red here
PLANTS = {
    # the version and what else is stamped
    "VERSION": STAMPED,
    "agent/skills/kiln-modding/references/versions.md": STAMPED,
    "tools/release/version.sh": STAMPED,
    "runner/kilnctl/src/main.rs": STAMPED,
    "crates/kiln-cli/src/main.rs": STAMPED,
    "launcher/src-tauri/src/main.rs": STAMPED,
    "launcher/src-tauri/build.rs": STAMPED,
    # crates of others, features, the compiler's settings
    "Cargo.lock": EVERY,
    "Cargo.toml": CRATES | LIBS,
    "crates/kiln-manage/Cargo.toml": CRATES | LIBS,
    "launcher/src-tauri/Cargo.toml": CRATES | LIBS,
    "launcher/src-tauri/src/Cargo.toml": CRATES | LIBS,
    "launcher/src-tauri/src/selfupdate/Cargo.toml": CRATES | LIBS,
    "crates/sfi/sfi-policy/Cargo.toml": CRATES | LIBS,
    "tools/launcher/shipped-runtime.sh": CRATES | LIBS,
    # sources of the libraries
    "crates/kiln-manage/src/lib.rs": LIBS,
    "crates/kiln-manage/build.rs": LIBS,
    "crates/kiln-stamp/src/lib.rs": LIBS,
    "launcher/src-tauri/src/lib.rs": LIBS,
    "launcher/src-tauri/src/selfupdate/lib.rs": LIBS,
    "crates/sfi/sfi-package/src/lib.rs": LIBS,
    "crates/sfi/kiln-sfi/src/state/safety.rs": LIBS,
    # files they embed: include_str!, include_bytes!, what kiln-manage's build script takes in without a word
    "schema/kiln.mod.schema.json": LIBS,
    "templates/mod/kiln.mod.json": LIBS,
    "mods/Kiln.Admin/kiln.mod.json": LIBS,
    "tools/package/admin.json": LIBS,
    "managed/Kiln.Sdk/Sdk/Kiln.Version.props": LIBS,
    "managed/services/Kiln.Visuals/Data/character-looks.tsv": LIBS,
    "native/services/vfx/expand.h": LIBS,
    "launcher/src/data/kiln-json.snapshot.json": LIBS | {"launcher-web"},
    "launcher/src/data/vendor-licenses/a.txt": LIBS | {"launcher-web"},
    "schema/fixtures/resolver/new.json": LIBS,
    "launcher/src-tauri/linux/io.frostdev.kiln.packages.xml": LIBS,
    "launcher/src-tauri/windows/app.manifest": LIBS,
    "branding/logo/kiln.ico": LIBS,
    "tools/animcook/animcook.py": LIBS,
    "tools/kfc/new_file.py": LIBS,
    "tools/soundcook/native/kiln_soundcook.cpp": {"cook-helper"} | both("rust") | STAMPED,
    "native/third_party/opus/a.c": {"cook-helper"} | both("rust") | STAMPED,
    # Tauri: its settings, what a window may do, the icons, the pages
    "launcher/src-tauri/tauri.conf.json": STAMPED,
    "launcher/src-tauri/tauri.nexus.conf.json": STAMPED,
    "launcher/src-tauri/capabilities/default.json": STAMPED,
    "launcher/src-tauri/icons/icon.ico": LIBS,
    "launcher/src-tauri/icons/32x32.png": LIBS,
    "launcher/src/App.svelte": {"launcher-web"} | STAMPED,
    "launcher/index.html": {"launcher-web"} | STAMPED,
    "launcher/bun.lock": {"fetch-launcher-bun", "launcher-web"} | STAMPED,
    "branding/logo/kiln.svg": {"launcher-web"} | STAMPED,
    "CREDITS.md": {"launcher-web"} | STAMPED,
    # how Windows programs are linked: also the sound helper, which the libraries for Linux wait for (the same bytes there: then nothing more runs)
    "pipeline/run/rust-link.py": {"cook-helper", "rust-deps-windows"} | both("rust") | STAMPED,
}
# what no program holds: nothing runs again
NOTHING = ("crates/kiln-manage/tests/a.rs", "runner/kilnctl/tests/a.rs", "launcher/tests/a.spec.ts", "launcher/src-tauri/tests/a.rs",
           "tools/kfc/tests/a.py", "launcher/src-tauri/nsis/hooks.nsh", "launcher/src-tauri/linux/kiln-launcher.desktop.hbs", "native/core/src/a.cpp", "managed/Kiln.Host/Program.cs", "README.md")


class MadeUpTree:
    """Every file is its own name, but for what is planted."""
    dirty, tree = False, ""

    def __init__(self, paths, version="0.2.0-dev.33.34", commit="c" * 40):
        self.files = {p: ("100755", hashlib.sha256(p.encode()).hexdigest()) for p in paths}
        self.said, self.commit = version, commit

    def plant(self, path):
        self.files[path] = ("100755", "planted")

    def row(self, path):
        return [path, *self.files[path]]

    def version(self):
        return self.said

    def commit_time(self):
        return "2026-01-02"


class Steps(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        with open(f"{KILN}/pipeline/steps.toml", encoding="utf-8") as f:
            text = f.read()
        every = tomllib.loads(text)
        names, todo = set(), list(every["target"]["programs"]["steps"])
        while todo:
            name = todo.pop()
            if name not in names:
                names.add(name)
                todo += (every["step"].get(name) or every["check"][name]).get("deps", [])
        # the tables as they are written, of these steps and of nothing else
        tables = re.split(r"(?m)^(?=\[)", text)
        cls.names = names
        cls.text = "schema = 1\n" + "".join(t for t in tables if t.startswith(("[settings]", "[target.programs]"))
                                            or (m := re.match(r"\[(?:step|check)\.([\w-]+)\]", t)) and m[1] in names)
        entries = [every["step"].get(n) or every["check"][n] for n in names]
        cls.paths = {re.sub(r"\*\*/|\*\*|\*", "x", p) for e in entries for p in e.get("src", []) if not p.startswith("!")}
        cls.paths |= {e["run"].split()[0] for e in entries} | set(PLANTS) | set(NOTHING)

    def keys(self, plant=None, image=IMAGE, text=None, env=None, **stamp):
        tree = MadeUpTree(self.paths, **stamp)
        if plant:
            tree.plant(plant)
        g = graphs.load(tree, {}, graphs.parse({"pipeline/steps.toml": text or self.text}))
        out, digests = {}, {}

        def visit(name):
            if name not in out:
                s = g.steps[name]
                for d in s.deps:
                    visit(d)
                sealed = image if s.kind in ("build", "pack") else "none"
                out[name] = digests[name] = keys.key_of(keys.material(s, tree, {}, digests, image=sealed, env=env or {}))
        for name in self.names:
            visit(name)
        return out

    def changed(self, **how):
        before, after = self.keys(), self.keys(**how)
        return {n for n in before if before[n] != after[n]}

    def test_each_plant_runs_the_right_steps_again(self):
        for path, want in PLANTS.items():
            with self.subTest(path):
                self.assertEqual(sorted(want), sorted(self.changed(plant=path)))

    def test_what_no_program_holds_runs_nothing_again(self):
        for path in NOTHING:
            with self.subTest(path):
                self.assertEqual(set(), self.changed(plant=path))

    def test_a_new_version_or_commit_compiles_no_library(self):
        self.assertEqual(STAMPED, self.changed(version="0.2.0-dev.33.35"))
        self.assertEqual(STAMPED, self.changed(commit="d" * 40))
        self.assertEqual(STAMPED, self.changed(env={"KILN_RELEASE_VERSION": "0.2.0-dev.33.35"}))

    def test_another_compiler_compiles_everything_again(self):
        self.assertEqual({"launcher-web", "cook-helper", "rust-sources"} | CRATES, self.changed(image="sha256:another"))

    def test_the_settings_that_the_libraries_read_as_they_are_compiled(self):
        for name in ("KILN_NEXUS_ENABLED", "KILN_NEXUS_OAUTH_CLIENT_ID", "KILN_NEXUS_OAUTH_REDIRECT_URI"):
            with self.subTest(name):
                self.assertEqual(both("rust") | STAMPED, self.changed(env={name: "1"}))

    def test_another_checksum_of_the_crates_is_another_build(self):
        sha = re.search(r'(?s)\[step\.fetch-rust-crates\].*?sha256  = "(\w+)"', self.text)[1]
        self.assertEqual({"fetch-rust-crates"} | CRATES, self.changed(text=self.text.replace(sha, "0" * 64)))

    def test_a_forgotten_file_is_seen_here(self):
        """The test itself: without its line in src a changed version would give the old programs."""
        less = self.text.replace('"VERSION", ', "")
        self.assertNotEqual(less, self.text)
        self.assertEqual(self.keys(text=less), self.keys(text=less, plant="VERSION"))


class CookTools(unittest.TestCase):
    def test_every_folder_that_the_build_script_embeds_is_a_source(self):
        """kiln-manage's build.rs embeds whole folders and names only their main files: a folder that is missing here would be left out."""
        with open(f"{KILN}/crates/kiln-manage/build.rs", encoding="utf-8") as f:
            tools = re.search(r"(?s)const TOOLS:.*?= \[(.*?)\];", f.read())[1]
        folders = re.findall(r'\("([\w-]+)",', tools)
        self.assertGreater(len(folders), 4)
        with open(f"{KILN}/pipeline/steps.toml", "rb") as f:
            src = tomllib.load(f)["step"]["rust-sources"]["src"]
        for folder in folders:
            self.assertIn(f"tools/{folder}/**", src)


class Stubs(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = tmp.name
        self.write("Cargo.toml", '[workspace]\nmembers = ["app"]\n')
        self.write("app/Cargo.toml", '[package]\nname = "app"\nversion = "1.0.0"\nautolib = false\nbuild = "build.rs"\n[[bin]]\nname = "app"\npath = "src/main.rs"\n'
                                     '[[test]]\nname = "slow"\n[dependencies]\nlib-a = { path = "../a" }\n[target."cfg(windows)".dependencies]\nlib-b = { path = "../b" }\n')
        self.write("a/Cargo.toml", '[package]\nname = "lib-a"\nversion = "1.0.0"\n[lib]\npath = "a.rs"\n')
        self.write("b/Cargo.toml", '[package]\nname = "lib-b"\nversion = "1.0.0"\n')
        self.stubs = script("rust-stubs")

    def write(self, name, text):
        os.makedirs(os.path.dirname(f"{self.root}/{name}"), exist_ok=True)
        with open(f"{self.root}/{name}", "w", encoding="utf-8") as f:
            f.write(text)

    def test_what_is_missing_gets_an_empty_file_and_what_is_there_stays(self):
        self.write("a/a.rs", "// real\n")
        made = {os.path.relpath(p, self.root) for p in self.stubs.write(self.root)}
        self.assertEqual({"app/src/main.rs", "app/build.rs", "app/tests/slow.rs", "b/src/lib.rs"}, made)
        with open(f"{self.root}/a/a.rs", encoding="utf-8") as f:
            self.assertEqual("// real\n", f.read())
        self.assertEqual([], self.stubs.write(self.root))

    def test_a_forgotten_source_is_named_and_gets_no_empty_file(self):
        self.write("a/a.rs", "")
        self.write("b/src/lib.rs", "")
        with self.assertRaises(SystemExit) as e:
            self.stubs.write(self.root, only=["app/src/main.rs"])
        self.assertEqual("rust-stubs: not among the sources of this step: app/build.rs", str(e.exception))
        self.assertFalse(os.path.exists(f"{self.root}/app/build.rs"))
        self.write("app/build.rs", "fn main() {}\n")
        self.assertEqual([], self.stubs.write(self.root, only=[]))

    def test_the_names_are_those_of_every_package_of_ours(self):
        self.assertEqual(["app", "lib-a", "lib-b"], [m["package"]["name"] for _, m in self.stubs.packages(self.root)])


class BunPackages(unittest.TestCase):
    LOCK = '''{"lockfileVersion": 1, "packages": {
      "kiln-launcher": ["kiln-launcher@workspace:"],
      "@a/b": ["@a/b@1.2.3", "", {"os": "linux", "cpu": "x64"}, "sha512-AAEC"],
      "mac": ["mac@1.0.0", "", {"os": "darwin"}, "sha512-AAEC"],
      "not-win": ["not-win@1.0.0", "", {"os": "!win32"}, "sha512-AAEC"],
      "nobody": ["nobody@1.0.0", "", {"os": "none"}, "sha512-AAEC"],
    }}'''

    def setUp(self):
        self.bun = script("bun-packages")

    def test_what_linux_installs_with_its_checksum(self):
        self.assertEqual({"@a/b/-/b-1.2.3.tgz": ("sha512", "000102"), "not-win/-/not-win-1.0.0.tgz": ("sha512", "000102")},
                         self.bun.packages(self.LOCK, "bun.lock"))

    def test_a_package_without_a_checksum_or_from_elsewhere_is_refused(self):
        for row in ('["x@1.0.0", "", {}]', '["x@1.0.0", "https://example.invalid/x.tgz", {}, "sha512-AAEC"]', '["x@github:a/b#1", {}, "a-b-1"]',
                    '["x@1.0.0", "", {}, "md5-AAEC"]'):
            with self.subTest(row), self.assertRaises(SystemExit):
                self.bun.packages('{"packages": {"x": %s}}' % row, "bun.lock")


class SharedLines(unittest.TestCase):
    def test_a_shell_reads_every_script(self):
        for name in ("rust-env", "rust-deps", "rust-sources", "rust", "rust-stamped", "launcher-web", "cook-helper", "check-programs"):
            r = subprocess.run(["bash", "-n", f"{RUN}/{name}.sh"], capture_output=True, text=True)
            self.assertEqual((0, ""), (r.returncode, r.stderr))


if __name__ == "__main__":
    unittest.main()

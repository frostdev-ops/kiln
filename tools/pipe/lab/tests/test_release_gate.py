# SPDX-License-Identifier: MIT
"""The steps around the labs of a release (pipeline/checks/gate.toml): what they lay out for a lab, and what they refuse."""
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tarfile
import tempfile
import tomllib
import unittest
import zipfile

REPO = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(REPO / "tools/pipe"))
from lab import mods  # noqa: E402

RUN = REPO / "pipeline/run"


def module(name):
    spec = importlib.util.spec_from_file_location(name.replace("-", "_"), RUN / f"{name}.py")
    m = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(m)
    return m


def packed(files):
    out = io.BytesIO()
    with zipfile.ZipFile(out, "w") as z:
        for name, data in files.items():
            z.writestr(name, data)
    return out.getvalue()


def checks(name="gate"):
    return tomllib.loads((REPO / f"pipeline/checks/{name}.toml").read_text(encoding="utf-8"))


class Folder(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.home = Path(tmp.name)
        for d in ("dep", "in/release/runtime", "in/release/source", "out", "tmp", "src"):
            (self.home / d).mkdir(parents=True)

    def put(self, path, data):
        to = self.home / path
        to.parent.mkdir(parents=True, exist_ok=True)
        to.write_bytes(data if isinstance(data, bytes) else data.encode())
        return to

    def step(self, script, *args, cwd=REPO, **env):
        h = self.home
        return subprocess.run([str(script), *args], cwd=cwd, capture_output=True, text=True, timeout=60, env={
            "PATH": os.environ["PATH"], "HOME": str(h), "TMPDIR": str(h / "tmp"), "PIPE_DEP": str(h / "dep"), "PIPE_IN": str(h / "in"), "PIPE_OUT": str(h / "out"),
            "PIPE_REPORT": str(h / "report.json"), "PIPE_SRC": str(cwd), "PYTHONDONTWRITEBYTECODE": "1", **env})


class OwnMods(Folder):
    PACKAGE = packed({"kiln.mod.json": '\ufeff{"id": "ours"}', "ours.dll": "x"})

    def lay(self, **zips):
        for name, files in zips.items():
            self.put(f"dep/fetch-mod-{name}/{name}.zip", packed(files))
        return self.step(RUN / "gate-own-mods.py")

    def test_a_package_and_a_folder(self):
        r = self.lay(a={"a-1.0.kiln": self.PACKAGE, "README.txt": "x"}, b={"theirs/kiln.mod.json": '{"id": "theirs"}', "theirs/data/x.json": "{}", "LICENSE": "x"})
        self.assertEqual(0, r.returncode, r.stderr)
        laid = sorted(str(p.relative_to(self.home / "out")) for p in (self.home / "out").rglob("*") if p.is_file())
        self.assertEqual(["own-mods/kiln/mods/a-1.0.kiln", "own-mods/kiln/mods/theirs/data/x.json", "own-mods/kiln/mods/theirs/kiln.mod.json"], laid)
        self.assertIn("2 mods: ours (a.zip), theirs (b.zip)", r.stdout)

    def test_what_is_no_mod_is_refused(self):
        for what, files in (("nothing", {"README.txt": "x"}), ("two packages", {"a.kiln": self.PACKAGE, "b.kiln": self.PACKAGE}),
                            ("two folders", {"a/kiln.mod.json": "{}", "b/kiln.mod.json": "{}"}), ("a mod without a folder", {"kiln.mod.json": '{"id": "x"}'})):
            with self.subTest(what):
                self.setUp()
                r = self.lay(a=files)
                self.assertEqual(1, r.returncode)
                self.assertIn("a.zip holds neither one .kiln package nor one mod's folder", r.stderr)

    def test_one_mod_twice_and_no_mod_at_all(self):
        self.assertIn("2 zips with the mods ours, ours", self.lay(a={"a.kiln": self.PACKAGE}, b={"b.kiln": self.PACKAGE}).stderr)
        self.setUp()
        self.assertIn("0 zips with the mods none", self.lay().stderr)


class Players(Folder):
    """gate-labbot.sh on a source archive whose build script only writes down what it was told."""

    BUILD = """#!/usr/bin/env bash
mkdir -p "$KILN_OUT/cmake/bin/services"
echo "$(cat "$(dirname "$0")/../VERSION")+$(date -u -d "@$SOURCE_DATE_EPOCH" +%Y%m%d).$KILN_GIT target $1" >"$KILN_OUT/cmake/bin/services/kiln-labbot.dll"
"""

    def release(self, source, runtime, build=BUILD):
        out = io.BytesIO()
        with tarfile.open(fileobj=out, mode="w:gz") as tar:
            for name, data, mode in (("VERSION", "0.2.0-dev\n", 0o644), ("native/build.sh", build, 0o755)):
                info = tarfile.TarInfo(f"kiln-1.0/{name}")
                info.size, info.mode = len(data), mode
                tar.addfile(info, io.BytesIO(data.encode()))
        self.put(source, out.getvalue())
        self.put(runtime, packed({"kiln-runtime.json": json.dumps(dict(kiln="1.0", git="abc1234", created="2026-12-25T04:01:08Z", version="1.0+20261225.abc1234"))}))

    def test_the_stamp_is_the_one_of_the_runtime(self):
        for which, source, runtime in (("this", "in/release/source/kiln-1.0-src.tar.gz", "in/release/runtime/kiln-runtime-1.0.zip"),
                                       ("last", "dep/fetch-last-source/kiln-1.0-src.tar.gz", "dep/fetch-last-runtime/kiln-runtime-1.0.zip")):
            with self.subTest(which):
                self.setUp()
                self.release(source, runtime)
                r = self.step(RUN / "gate-labbot.sh", which)
                self.assertEqual(0, r.returncode, r.stderr)
                self.assertEqual("1.0+20261225.abc1234 target kiln-labbot\n", (self.home / "out/tools/kiln/services/kiln-labbot.dll").read_text())
                self.assertIn("in no release", r.stdout)

    def test_another_stamp_and_two_archives_are_refused(self):
        self.release("in/release/source/kiln-1.0-src.tar.gz", "in/release/runtime/kiln-runtime-1.0.zip", self.BUILD.replace("$KILN_GIT", "fffffff"))
        r = self.step(RUN / "gate-labbot.sh", "this")
        self.assertEqual((1, True), (r.returncode, "does not carry the stamp of Kiln 1.0+20261225.abc1234" in r.stderr), r.stderr)
        self.put("in/release/source/kiln-1.1-src.tar.gz", b"x")
        self.assertIn("one source archive and one runtime zip are needed", self.step(RUN / "gate-labbot.sh", "this").stderr)


class ServerPack(Folder):
    def test_the_last_ones(self):
        self.put("dep/fetch-last-server/kiln-server-1.0.zip", packed({"dinput8.dll": "x", "kiln/core.dll": "x"}))
        r = self.step(RUN / "gate-kiln.py", "last")
        self.assertEqual((0, True), (r.returncode, (self.home / "out/server/kiln/core.dll").is_file()), r.stderr)

    def test_a_pack_that_is_none(self):
        self.put("dep/fetch-last-server/kiln-server-1.0.zip", packed({"readme.txt": "x"}))
        self.assertIn("no dinput8.dll or no kiln/", self.step(RUN / "gate-kiln.py", "last").stderr)
        self.assertIn("0 files kiln-runtime-*.zip, not one", self.step(RUN / "gate-kiln.py", "this").stderr)


class LabStep(Folder):
    def lab(self, code, *args):
        """gate-lab.sh beside a lab runner that ends with this code."""
        here = self.home / "src"
        (here / "pipeline/run").mkdir(parents=True, exist_ok=True)
        (here / "labs/gate-a").mkdir(parents=True, exist_ok=True)
        (here / "labs/gate-b").mkdir(parents=True, exist_ok=True)
        (here / "labs/other").mkdir(parents=True, exist_ok=True)
        for n in ("gate-lab.sh", "dotnet-env.sh"):
            self.put(f"src/pipeline/run/{n}", (RUN / n).read_text()).chmod(0o755)
        self.put("src/pipeline/run/unpack.py", "")
        self.put("src/tools/pipe/pipe", f"import sys\nprint(*sys.argv[1:])\nsys.exit({code})\n")
        (self.home / "report.json").unlink(missing_ok=True)
        r = self.step("pipeline/run/gate-lab.sh", *args, cwd=here)
        self.assertEqual(code, r.returncode, r.stderr)
        return r.stdout.strip(), json.loads(p.read_text())["verdict"] if (p := self.home / "report.json").exists() else ""

    def test_what_the_runner_is_asked(self):
        self.assertEqual(("lab ready", ""), self.lab(0, "ready"))
        self.assertEqual(("lab check --compile gate-a gate-b", ""), self.lab(0, "mods"))
        dep = self.home / "dep"
        self.assertEqual((f"lab run gate-a --runtime {dep}/gate-kiln/server --tools {dep}/gate-labbot/tools --last {dep}/gate-kiln-last/server "
                          f"--last-tools {dep}/gate-labbot-last/tools --also own-mods={dep}/gate-own-mods/own-mods", ""), self.lab(0, "run", "labs/gate-a"))

    def test_a_machine_that_cannot_is_no_red(self):
        self.assertEqual("INFRA", self.lab(3, "ready")[1])
        self.assertEqual("BROKEN", self.lab(4, "mods")[1])


class LastRelease(unittest.TestCase):
    LAST = module("last-release")

    def listed(self, version="0.2.0-dev.9.1", without=""):
        return "".join(f"{i:064x}  {path.format(version)}\n" for i, (step, (path, _)) in enumerate(self.LAST.FILES.items()) if step != without) + f"{9:064x}  README.txt\n"

    def test_the_file_is_what_the_script_writes(self):
        version, text = self.LAST.made_from(self.listed())
        self.assertEqual("0.2.0-dev.9.1", version)
        self.assertEqual(len(self.LAST.FILES), len(tomllib.loads(text)["step"]))
        self.assertEqual("", self.LAST.wrong_with(text, version))
        self.assertIn("brings 0.2.0-dev.9.1, but the last release is 0.2.0-dev.9.2", self.LAST.wrong_with(text, "0.2.0-dev.9.2"))
        self.assertIn("not as last-release.py writes it", self.LAST.wrong_with(text.replace("est_s  = 10", "est_s  = 11", 1), version))
        self.assertIn("brings no release", self.LAST.wrong_with("schema = 1\n", version))

    def test_a_folder_that_is_no_whole_release(self):
        with self.assertRaisesRegex(SystemExit, "do not name runtime/kilnctl.exe"):
            self.LAST.made_from(self.listed(without="kilnctl-exe"))
        for text in ("", self.listed(without="runtime"), self.listed("0.2.0-dev.9.1+beta.2")):
            with self.assertRaisesRegex(SystemExit, "not one"):
                self.LAST.made_from(text)

    def test_the_one_that_is_there(self):
        text = (REPO / self.LAST.STEPS).read_text(encoding="utf-8")
        version = re.search(r"/downloads/([^/]+)/", text)[1]
        self.assertEqual("", self.LAST.wrong_with(text, version))


class Catalogue(unittest.TestCase):
    def test_a_lab_of_the_gate_is_asked_for(self):
        """The release asks for labs/gate-*: a gate with another name would never run, and one that says it is none would run all the same."""
        for f in sorted((REPO / "labs").glob("*/scenario.toml")):
            gate = tomllib.loads(f.read_text(encoding="utf-8")).get("gate", False)
            self.assertEqual(f.parent.name.startswith("gate-"), gate, f)

    def test_the_mods_are_built_for_the_very_steps_that_need_them(self):
        """A lab mod's part is named after its sources and Kiln's. The two steps have to see the same ones, or each lab builds them again."""
        entries = checks()["check"]
        of_mods, of_labs = set(entries["gate-lab-mods"]["src"]), set(entries["gate-lab"]["src"])
        self.assertEqual({"pipeline/run/dotnet-env.sh", "pipeline/run/unpack.py"}, of_mods - of_labs)
        self.assertEqual(set(), of_labs - of_mods)
        for shared in mods.SHARED:
            self.assertTrue(any(shared == p or p.endswith(("**", "*")) and shared.startswith(p.rstrip("*")) or p == "*" and "/" not in shared for p in of_labs)
                            or shared.rstrip("/") + "/**" in of_labs or shared.split("/")[0] + "/**" in of_labs, shared)

    def test_each_lab_gets_both_kilns(self):
        entry = checks()["check"]["gate-lab"]
        self.assertLessEqual({"gate-kiln", "gate-kiln-last", "gate-labbot", "gate-labbot-last", "gate-own-mods", "gate-ready", "gate-lab-mods"}, set(entry["deps"]))
        steps = {**checks()["step"], **checks("last-release")["step"], **checks("managed")["step"]}
        for name, e in steps.items():
            for d in e.get("deps", []):
                if name.startswith("gate-") and not d.startswith("stage:"):
                    self.assertIn(d, steps, name)


if __name__ == "__main__":
    unittest.main()

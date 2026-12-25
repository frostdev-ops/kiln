# SPDX-License-Identifier: MIT
"""The release's checks in the engine beside the ones of tools/release/checks.sh: the same lines, every file looked at, and release.sh's
switch between the two (KILN_PIPE_STAGES, tools/release/lib/pipe-checks.sh)."""
import importlib.util
import os
import re
import shlex
import shutil
import subprocess
import tomllib
import unittest

from tests.made_up import PIPE, MadeUp

import graph as graphs
import keys

KILN = os.path.dirname(os.path.dirname(PIPE))
RELEASE = f"{KILN}/tools/release"
V = "1.2.3-dev.4"
NEW = ["every Rust program is built with the Rust that its own part pins (Enshwick's DLL: Enshwick's own)",
       "ShroudForge's source is public: the fork's branch holds the pinned commit; version.json, source archive and notices name it"]
FILES = f"""README.txt THIRD-PARTY-NOTICES.txt linux/kiln-launcher_{V}_amd64.AppImage linux/kiln-launcher_{V}_amd64.AppImage.sig
 linux/kiln-launcher_{V}_amd64.deb windows/kiln-launcher_{V}_x64-setup.exe windows/kiln-launcher_{V}_x64-setup.exe.sig
 nexus/linux/kiln-launcher_{V}_amd64.AppImage nexus/linux/kiln-launcher_{V}_amd64.deb nexus/windows/kiln-launcher_{V}_x64-setup.exe
 nexus/README.txt runtime/kiln-runtime-{V}.zip runtime/kiln-server-{V}.zip runtime/kilnctl runtime/kilnctl.exe runtime/kiln@.service
 runtime/deeper/a.zip sdk/kiln sdk/kiln.exe sdk/Kiln.Sdk.{V}.nupkg sdk/kiln-library-check-{V}.zip sdk/library-check/a.dll sdk/api/index.html
 sdk/api/a/b.html sdk/feed/index.json sdk/x.vsix samples/a.zip samples/deep/b.zip source/kiln-{V}-src.tar.gz source/other-src.tar.gz
 updates/github/latest.json a-new-folder/a-new-file.bin a-new-folder/kiln-launcher_9_amd64.deb""".split()


def bash(text, **env):
    return subprocess.run(["bash", "-c", "set -euo pipefail\n" + text], env={"PATH": os.environ["PATH"], "HOME": "/nowhere", **env}, text=True,
                          capture_output=True, timeout=60)


class TheCatalogue(MadeUp):
    def setUp(self):
        super().setUp()
        for p in ("pipeline/steps.toml", "pipeline/checks/release.toml"):
            os.makedirs(os.path.dirname(f"{self.repo}/{p}"), exist_ok=True)
            shutil.copy(f"{KILN}/{p}", f"{self.repo}/{p}")
            with open(f"{KILN}/{p}", "rb") as f:
                entries = tomllib.load(f)
            for e in (*entries.get("step", {}).values(), *entries.get("check", {}).values()):
                for x in (e["run"].split()[0], *e["src"]):  # a file for each pattern: what is in it does not matter here
                    if ":" not in x and not os.path.exists(f"{self.repo}/{x.replace('*', 'x')}"):
                        self.write(x.replace("*", "x"), "", 0o755)
        self.commit()
        self.rel = f"{self.home}/release"
        for f in FILES:
            os.makedirs(os.path.dirname(f"{self.rel}/{f}"), exist_ok=True)
            with open(f"{self.rel}/{f}", "wb"):
                pass
        with open(f"{self.rel}/SHA256SUMS", "w", encoding="ascii"):
            pass
        os.mkdir(f"{self.home}/scratch")
        tree = keys.Tree.of(self.repo, f"{self.home}/scratch")
        self.addCleanup(os.chdir, os.getcwd())
        self.graph = graphs.load(tree, {"release": keys.Folder("release", self.rel)})

    def old_lines(self):
        """The texts that run_checks of checks.sh gives a normal dev release, from running it with a check that only writes them down."""
        for d in ("work/stage/sfi", "src/tools/sfi", "src/launcher/src-tauri"):
            os.makedirs(f"{self.home}/{d}")
        for f, text in (("src/tools/sfi/sfi_stage.py", ""), ("src/launcher/src-tauri/tauri.conf.json", '{"plugins": {"updater": {"pubkey": "x"}}}')):
            with open(f"{self.home}/{f}", "w", encoding="ascii") as out:
                out.write(text)
        r = bash(f"""work={self.home}/work src={self.home}/src out={self.rel} lib=/nowhere key=/nowhere/key version={V} build_id={V} nexus_build=1
                     setup=x nexus_setup=x rpm="" signing=1 A=a D=d S=s updater_files=() feed_url=https://frostdev.io/kiln/downloads/{V}/sdk/feed/
                     source {RELEASE}/checks.sh
                     check() {{ printf '%s\\n' "$1"; }}
                     run_checks""")
        self.assertEqual(0, r.returncode, r.stderr)
        return r.stdout.splitlines()

    def test_the_same_lines_in_the_same_order_as_checks_sh_and_two_new_ones(self):
        lines = []
        for s in self.graph._names("release-checks"):
            why = self.graph.steps[s].why
            if why not in lines:
                lines.append(why)
        old = self.old_lines()
        self.assertEqual(30, len(old))
        self.assertEqual(old + NEW, lines)

    def test_the_scan_sees_every_file_once(self):
        seen = {}
        for s in self.graph.steps.values():
            if s.entry.startswith("check-scan"):
                for f in dict(s.inputs)["release"]:
                    seen.setdefault(f, []).append(s.name)
        self.assertEqual({*FILES, "SHA256SUMS"}, set(seen), "a file that no scan step names is never looked at")
        self.assertEqual({}, {f: s for f, s in seen.items() if len(s) > 1})

    def test_a_scan_step_names_the_same_files_in_both_tries(self):
        """All of what its src names when it sees only that, and no other when it sees the whole release (a red step's second try)."""
        self.write("bin/python3", f'#!/bin/sh\nshift 3\nprintf "%s\\n" "$@" >{self.home}/asked\n', 0o755)
        steps = [s for s in self.graph.steps.values() if s.entry.startswith("check-scan")]
        self.assertLess(8, len(steps))
        for s in steps:
            own = sorted({*dict(s.inputs)["release"]} - {"SHA256SUMS"})  # the list itself is not looked at
            for view, files in (("own", dict(s.inputs)["release"]), ("whole", [*FILES, "SHA256SUMS"])):
                with self.subTest(step=s.name, view=view):
                    root = f"{self.home}/views/{s.name}-{view}"
                    for f in files:
                        os.makedirs(os.path.dirname(f"{root}/release/{f}"), exist_ok=True)
                        open(f"{root}/release/{f}", "w").close()
                    r = bash(shlex.join([f"{KILN}/{s.run[0]}", *s.run[1:]]), PATH=f"{self.repo}/bin:{os.environ['PATH']}", PIPE_IN=root, TMPDIR=self.home,
                             KILN_BUILD_HOME="/home/somebody")
                    self.assertEqual(0, r.returncode, r.stdout + r.stderr)
                    with open(f"{self.home}/asked", encoding="utf-8") as f:
                        asked = f.read().splitlines()
                    self.assertEqual([f"{root}/release", *own], asked[:asked.index("--tmp")])

    def test_every_check_of_this_file_is_asked_for(self):
        """check-rpm is not: only a stable release has an rpm, and pipe-checks.sh asks for it then."""
        asked = {self.graph.steps[s].entry for s in self.graph._names("release-checks")}
        self.assertEqual({"check-rpm"}, set(self.graph.entries) - asked)

    def test_the_start_test_wants_only_the_folder_that_its_step_gives_it(self):
        """The step of the Nexus build has no linux/. The made-up distro ends the script before it needs Docker."""
        started = "--distro ubuntu22|arch2024\n"
        for kind, has, says in (("nexus", "nexus/linux", started), ("nexus", "linux", "start-test: no Nexus Linux build\n"),
                                ("direct", "linux", started), ("direct", "nexus/linux", "usage: ")):
            with self.subTest(kind=kind, has=has):
                rel = f"{self.home}/start-{kind}-{has.replace('/', '-')}"
                os.makedirs(f"{rel}/{has}")
                r = bash(f"{RELEASE}/linux-build/start-test.sh {rel} --distribution {kind} --distro made-up --out {rel}-out")
                self.assertEqual(2, r.returncode)
                self.assertTrue(r.stderr.startswith(says), r.stderr)


class TheSwitch(MadeUp):
    def stage(self, **env):
        """release.sh's stage 10 with stand-ins for the two ways."""
        with open(f"{RELEASE}/release.sh", encoding="utf-8") as f:
            text = f.read()
        stage = re.search(r"^# -+ 10\. checks\n(.*?)^# The API record:", text, re.S | re.M)[1]
        os.makedirs(f"{self.home}/here/lib", exist_ok=True)
        for f, name in (("checks.sh", "run_checks"), ("lib/pipe-checks.sh", "pipe_checks")):
            with open(f"{self.home}/here/{f}", "w", encoding="ascii") as out:
                out.write(f'{name}() {{ results+=("PASS  by {name}"); [[ -z ${{RED:-}} ]] || results+=("FAIL  x"); }}\n')
        r = bash(f"""here={self.home}/here lib={self.home}/here/lib log={self.home}/log checks=1 work=/nowhere cur_stage=checks
                     stage_run() {{ true; }}; step() {{ :; }}; stage_done() {{ echo "stamped $*"; }}; resume_py() {{ echo "not stamped"; }}
                     {stage}""", **env)
        self.assertEqual(0, r.returncode, r.stderr)
        return r.stdout

    def test_without_the_word_the_old_checks_run(self):
        for env in ({}, {"KILN_PIPE_STAGES": ""}, {"KILN_PIPE_STAGES": "launcher"}, {"KILN_PIPE_STAGES": "prechecks checks2"}):
            self.assertEqual("PASS  by run_checks\nstamped checks --data results=PASS  by run_checks\n", self.stage(**env), env)

    def test_with_the_word_the_engine_does_them(self):
        for v in ("checks", "launcher checks", "checks launcher"):
            self.assertEqual("PASS  by pipe_checks\nstamped checks --data results=PASS  by pipe_checks\n", self.stage(KILN_PIPE_STAGES=v), v)

    def test_a_red_line_leaves_the_stage_open(self):
        self.assertEqual("PASS  by pipe_checks\nFAIL  x\nnot stamped\n", self.stage(KILN_PIPE_STAGES="checks", RED="1"))

    # ------------------------------------------------------------ pipe-checks.sh itself

    HERE = ("worktree=0 channel=dev name=1.0 launcher_only=0 skip_windows=0 signing=1 host_build=0 feed_url=https://frostdev.io/kiln/downloads/1.0/sdk/feed/ "
            "version=1.0 rpm= key=/nowhere/key results=()")

    def refused(self, change="", **env):
        r = bash(f"{self.HERE} repo={self.repo} full=$(git -C {self.repo} rev-parse HEAD~1)\n{change}\n"
                 f"source {RELEASE}/lib/pipe-checks.sh; pipe_checks_refused", **env)
        self.assertEqual("", r.stderr)
        return r.stdout.strip()

    def test_builds_that_the_steps_do_not_fit(self):
        self.write("a.txt", "a\n")
        self.commit()
        self.write("tools/release/x.sh", "newer release tools\n")
        self.write("pipeline/steps.toml", "newer steps\n")
        self.commit()
        self.assertEqual("", self.refused())
        for change, words in (("worktree=1", "the working tree"), ("channel=beta", "a test build"), ("launcher_only=1", "launcher alone"),
                              ("skip_windows=1", "without the Windows"), ("signing=0", "not signed"), ("host_build=1", "own glibc"),
                              ("feed_url=https://example.invalid/", "KILN_FEED_URL")):
            self.assertIn(words, self.refused(change), change)
        self.assertIn("KILN_RELEASE_OVERLAY", self.refused(KILN_RELEASE_OVERLAY="/x"))
        self.write("b.txt", "nobody added it\n")
        self.assertIn("uncommitted files", self.refused())
        self.commit()
        self.assertIn("sources are not the ones of", self.refused(f"full=$(git -C {self.repo} rev-parse HEAD~2)"))

    def go(self, steps, after=""):
        """pipe_checks with the real engine on made-up checks. -> (results, release.log)"""
        os.makedirs(f"{self.home}/here/linux-build", exist_ok=True)
        with open(f"{self.home}/here/linux-build/start-image.sh", "w", encoding="ascii") as f:
            f.write("#!/bin/sh\necho two images\n")
        os.chmod(f"{self.home}/here/linux-build/start-image.sh", 0o755)
        os.makedirs(f"{self.home}/out", exist_ok=True)
        with open(f"{self.home}/out/a.txt", "w", encoding="ascii") as f:
            f.write("a\n")
        shutil.copytree(PIPE, f"{self.repo}/tools/pipe", ignore=shutil.ignore_patterns("tests", "__pycache__"), dirs_exist_ok=True)
        self.write(".gitignore", "__pycache__/\n")
        self.steps(steps)
        self.commit()
        r = bash(f"""{self.HERE} repo={self.repo} full=$(git -C {self.repo} rev-parse HEAD) here={self.home}/here lib={RELEASE}/lib
                     out={self.home}/out work={self.home}/work log={self.home}/log; mkdir -p "$work"
                     note() {{ echo "$*" | tee -a "$log"; }}
                     source {RELEASE}/lib/pipe-checks.sh
                     {after}
                     pipe_checks
                     printf '%s\\n' "${{results[@]}}" """, **{k: v for k, v in self.env().items() if k not in ("PIPE_STORE", "PIPE_RUNS")})
        self.assertEqual(0, r.returncode, r.stderr + r.stdout)
        with open(f"{self.home}/log", encoding="utf-8") as f:
            return r.stdout.splitlines(), f.read()

    def one(self, name, script, more=""):
        self.write(f"pipeline/run/{name}.sh", "#!/usr/bin/env bash\n" + script + "\n")
        return (f'[step.{name}]\nrun = "pipeline/run/{name}.sh"\nsrc = ["release:a.txt"]\nkind = "check"\ntier = "release"\nclass = "release"\n'
                f'why = "the text of {name}"\n{more}\n')

    HEAD = '[input.release]\nwhy = "x"\n[target.release-checks]\nwhy = "x"\nsteps = [%s]\n'

    def test_its_lines_and_its_log(self):
        text = self.HEAD % '"check-a", "check-ubuntu-direct", "check-c", "check-d"'
        text += self.one("check-a", "echo PASS  not a result; cat $PIPE_IN/release/a.txt")
        text += self.one("check-ubuntu-direct", "echo a picture >$PIPE_OUT/screen.png", 'out = ["screen.*"]')
        text += self.one("check-c", 'echo "FAIL  what is wrong"; exit 1')
        text += self.one("check-d", """echo '{"verdict": "UNSURE", "message": "x"}' >$PIPE_REPORT; exit 1""")
        lines, log = self.go(text)
        self.assertEqual(["PASS  the text of check-a", "PASS  the text of check-ubuntu-direct",
                          f"FAIL  the text of check-c (see pipe log check-c) (see {self.home}/log)",
                          f"FAIL  the text of check-d (see pipe log check-d) [UNSURE] (see {self.home}/log)"], lines)
        self.assertIn("  | FAIL  what is wrong", log)
        self.assertNotRegex(log, r"(?m)^(PASS|FAIL)  ")  # remote-verify.sh counts the lines that begin so
        with open(f"{self.home}/work/checks/start-ubuntu22/screen.png", encoding="ascii") as f:
            self.assertEqual("a picture\n", f.read())

    def test_an_engine_that_cannot_start_is_a_fail(self):
        lines, log = self.go(self.HEAD % '"check-a"' + "[step.check-a]\nrun = 5\n")
        self.assertEqual([f"FAIL  release-checks gave no results: tools/pipe ended with 4 (see {self.home}/log)"], lines)
        self.assertIn("pipeline/steps.toml", log)

    def test_all_green_but_an_engine_that_ended_badly_is_a_fail(self):
        spec = importlib.util.spec_from_file_location("pipe_checks", f"{RELEASE}/lib/pipe_checks.py")
        m = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(m)
        self.assertEqual(["PASS  a"], m.results(["PASS  a"], 0))
        self.assertEqual(["PASS  a", "FAIL  the checks in tools/pipe ended with exit code 3"], m.results(["PASS  a"], 3))
        self.assertEqual(["FAIL  b [NOT RUN]"], m.results(["NOT RUN  b"], 1))

    def test_an_rpm_is_asked_for_when_there_is_one(self):
        text = self.HEAD % '"check-a"' + self.one("check-a", "true") + self.one("check-rpm", "echo no kiln-launcher in it; exit 1")
        lines, _ = self.go(text, after="rpm=x.rpm")
        self.assertEqual(["PASS  the text of check-a", f"FAIL  the text of check-rpm (see pipe log check-rpm) (see {self.home}/log)"], lines)


if __name__ == "__main__":
    unittest.main()

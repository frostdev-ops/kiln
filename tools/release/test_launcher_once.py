#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The direct Linux launcher is compiled once in a release: tools/launcher/build-linux.sh --bundle-only packs the program of
the build before again, and release.sh uses it for the AppImage with the complete notices. Tauri is a stand-in here.
Run: python3 -I tools/release/test_launcher_once.py"""
import os, re, shutil, subprocess, tempfile, unittest
from pathlib import Path
HERE = Path(__file__).resolve().parent
REPO = HERE.parent.parent
MARK = "__TAURI_BUNDLE_TYPE_VAR_UNK"
# `tauri build` compiles (a line in the log) and packs; `tauri bundle` packs what lies in the target folder
BUN = r"""#!/usr/bin/env bash
echo "$*" >>"$STUB_LOG"
[[ $1 == x && $2 == tauri ]] || exit 0
t=$CARGO_TARGET_DIR/release
if [[ $3 == build ]]; then
  mkdir -p "$t/deps"
  echo "program $(wc -l <"$STUB_LOG") %s" >"$t/deps/kiln-launcher"
  ln -f "$t/deps/kiln-launcher" "$t/kiln-launcher"
fi
mkdir -p "$t/bundle/appimage" "$t/bundle/deb"
[[ $* != *appimage* ]] || cp "$t/kiln-launcher" "$t/bundle/appimage/k.AppImage"
[[ $* != *deb* ]] || cp "$t/kiln-launcher" "$t/bundle/deb/k.deb"
""" % MARK


class Scratch(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="launcher-once-")
        self.addCleanup(tmp.cleanup)
        self.root = Path(os.path.realpath(tmp.name))
        self.src = self.root / "src"
        (self.src / "tools/launcher").mkdir(parents=True)
        for n in ("build-linux.sh", "shipped-runtime.sh"):
            shutil.copy2(REPO / "tools/launcher" / n, self.src / "tools/launcher" / n)
        (self.src / "launcher/node_modules").mkdir(parents=True)
        (self.src / "launcher/src-tauri").mkdir()
        (self.src / "launcher/src-tauri/Cargo.toml").write_text('[features]\ndefault = ["self-update"]\n')
        bun = self.root / "bin/bun"
        bun.parent.mkdir()
        bun.write_text(BUN)
        bun.chmod(0o755)
        self.log = self.root / "bun.log"
        self.log.write_text("")
        self.env = {"PATH": f"{bun.parent}:{os.environ['PATH']}", "HOME": str(self.root), "STUB_LOG": str(self.log),
                    "KILN_OUT": str(self.root / "out"), "CARGO_TARGET_DIR": str(self.root / "cargo")}
        self.bundles = self.root / "out/bundles/linux"

    def build(self, *args):
        return subprocess.run(["bash", str(self.src / "tools/launcher/build-linux.sh"), "--runtime", "none", *map(str, args)],
                              env=self.env, capture_output=True, text=True, timeout=60)

    def tauri(self):
        return [l.split()[2] for l in self.log.read_text().splitlines() if l.startswith("x tauri ")]


class BundleOnly(Scratch):
    def test_packs_the_given_program_and_compiles_nothing(self):
        r = self.build("--version", "1.2.3")
        self.assertEqual(0, r.returncode, r.stderr)
        program = self.root / "kept"
        shutil.copy2(self.bundles / "kiln-launcher", program)
        deb = (self.bundles / "k.deb").read_bytes()
        # another program at the same place, as after the Nexus build
        cargo = self.root / "cargo/release"
        (cargo / "deps/kiln-launcher").write_text("another program " + MARK)
        r = self.build("--bundles", "appimage", "--version", "1.2.3", "--config", '{"a":1}', "--bundle-only", program)
        self.assertEqual(0, r.returncode, r.stderr)
        self.assertEqual(["build", "bundle"], self.tauri())
        self.assertEqual(program.read_bytes(), (self.bundles / "k.AppImage").read_bytes())
        self.assertEqual(deb, (self.bundles / "k.deb").read_bytes())  # stays
        self.assertEqual("another program " + MARK, (cargo / "deps/kiln-launcher").read_text())  # Cargo's own copy is not written
        last = self.log.read_text().splitlines()[-1]
        for arg in ('--config {"version":"1.2.3"}', '--config {"a":1}', '--config {"bundle":{"resources":{}}}'):
            self.assertIn(arg, last)

    def test_refuses_what_it_cannot_pack(self):
        good, patched = self.root / "good", self.root / "patched"
        good.write_text("x " + MARK)
        patched.write_text("x __TAURI_BUNDLE_TYPE_VAR_DEB")
        for args, why in ((("--bundle-only", self.root / "missing"), "no program at"),
                          (("--bundle-only", patched), "not a launcher as it was compiled"),
                          (("--nexus", "--bundle-only", good), "not the Nexus build")):
            with self.subTest(why=why):
                r = self.build(*args)
                self.assertEqual(2, r.returncode)
                self.assertIn(why, r.stderr)
        self.assertEqual([], self.tauri())


class ReleaseSh(Scratch):
    """The lines of release.sh that make the AppImage with the complete notices."""
    text = (HERE / "release.sh").read_text(encoding="utf-8")

    def final(self, program="compiled once " + MARK, **env):
        kept = self.root / "work/launcher-program/kiln-launcher"
        if program:
            kept.parent.mkdir(parents=True, exist_ok=True)
            kept.write_text(program)
        start = self.text.index('once=(--bundle-only "$lin_program")')
        part = self.text[start:self.text.index("\nmade=(", start)]
        script = "\n".join(["set -euo pipefail", "note() { echo \"note: $*\"; }", "quiet() { \"$@\"; }", "linux() { bash \"$@\"; }",
                            "resources() { echo '{}'; }", "runtime_zip=none version=1.2.3 notices=n", "lib=lib direct=()",   # 1.0's runtime pin, in front of a direct build
                            "python3() { echo \"checked: $*\"; }",   # release.py's check of the built pages
                            f"src={self.src} lin_program={kept}", part])
        r = subprocess.run(["bash", "-c", script], env={**self.env, **env}, capture_output=True, text=True, timeout=60)
        self.assertEqual(0, r.returncode, r.stderr)
        return r.stdout

    def test_the_appimage_with_the_notices_is_only_packed(self):
        self.assertNotIn("checked:", self.final())   # the pages of this program were checked where it was compiled
        self.assertEqual(["bundle"], self.tauri())
        self.assertIn("compiled once", (self.bundles / "k.AppImage").read_text())

    def test_the_switch_compiles_it_again(self):
        self.assertIn("checked: lib/release.py frontend", self.final(KILN_LAUNCHER_COMPILE_ONCE="0"))
        self.assertEqual(["build"], self.tauri())

    def test_without_a_program_or_with_an_older_commits_script_it_is_compiled_and_said(self):
        self.assertIn("compiled a second time", self.final(program=""))
        self.assertIn("compiled a second time", self.final(program="x __TAURI_BUNDLE_TYPE_VAR_RPM"))
        sh = self.src / "tools/launcher/build-linux.sh"
        sh.write_text(re.sub(r"    --bundle-only\).*\n", "", sh.read_text()))
        self.assertIn("compiled a second time", self.final())
        self.assertEqual(["build", "build", "build"], self.tauri())

    def test_the_program_is_kept_and_stamped_with_the_build_that_made_it(self):
        stage = self.text[self.text.index("if stage_run launcher-linux;"):self.text.index("sdk_pid=\"\"\nsdk_and_vsix()")]
        self.assertIn('install -D -m 755 "$lin/kiln-launcher" "$lin_program"', stage)
        self.assertIn('stage_done launcher-linux -- "$notices" "$lin_program"', stage)


if __name__ == "__main__":
    unittest.main()

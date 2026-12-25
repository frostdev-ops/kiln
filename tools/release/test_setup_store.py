#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The Windows setup stores the runtime zip as it is: tools/launcher/nsis-store-runtime/makensis changes the script Tauri
wrote and runs the real makensis. Tauri is a stand-in here; one test packs a small setup when makensis and 7z are there.
Run: python3 -I tools/release/test_setup_store.py"""
import os, shutil, subprocess, tempfile, unittest
from pathlib import Path
HERE = Path(__file__).resolve().parent
LAUNCHER = HERE.parent / "launcher"
WRAPPER = LAUNCHER / "nsis-store-runtime/makensis"
NSI = '''\ufeffUnicode true
!if "lzma" == "none"
  SetCompress off
!else
  SetCompressor /SOLID "lzma"
!endif
OutFile "out.exe"
InstallDir "$TEMP\\x"
Section Install
  SetOutPath $INSTDIR
  File /a "/oname=LICENSE.txt" "%(d)s/LICENSE"
    File /a "/oname=runtime/kiln-runtime.zip" "%(d)s/dist/kiln-runtime-1.zip"
  File /a "/oname=python/x.txt" "%(d)s/x.txt"
SectionEnd
'''


class Base(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="setup-store-")
        self.addCleanup(tmp.cleanup)
        self.d = Path(os.path.realpath(tmp.name))
        self.nsi = self.d / "installer.nsi"
        self.nsi.write_text(NSI % {"d": self.d}, encoding="utf-8")
        self.real = self.d / "real/makensis"
        self.real.parent.mkdir()
        self.real.write_text('#!/bin/sh\necho "real: $*"\nexit 7\n')
        self.real.chmod(0o755)

    def run_wrapper(self, *args, real=None):
        return subprocess.run([str(WRAPPER), *args, str(self.nsi)], capture_output=True, text=True, timeout=120, cwd=self.d,
                              env={**{k: v for k, v in os.environ.items() if k in ("PATH", "NSISDIR")},
                                   "KILN_MAKENSIS": str(real or self.real)})


class Script(Base):
    def test_only_the_runtime_is_stored_and_the_real_makensis_runs(self):
        for eol in ("\n", "\r\n"):
            with self.subTest(eol=repr(eol)):
                before = (NSI % {"d": self.d}).replace("\n", eol)
                self.nsi.write_bytes(before.encode())
                r = self.run_wrapper("-INPUTCHARSET", "UTF8", "-V3")
                self.assertEqual(7, r.returncode, r.stderr)  # the real one's own code
                self.assertIn(f"real: -INPUTCHARSET UTF8 -V3 {self.nsi}", r.stdout)
                line = f'    File /a "/oname=runtime/kiln-runtime.zip" "{self.d}/dist/kiln-runtime-1.zip"{eol}'
                want = before.replace('SetCompressor /SOLID "lzma"', 'SetCompressor "lzma"').replace(
                    line, f"    SetCompress off{eol}{line}    SetCompress auto{eol}")
                self.assertEqual(want.encode(), self.nsi.read_bytes())

    def test_a_script_written_another_way_stops_the_build(self):
        text = NSI % {"d": self.d}
        runtime = next(l for l in text.splitlines(True) if "kiln-runtime.zip" in l)
        for name, changed, why in (("no solid", text.replace('/SOLID "lzma"', '/SOLID /FINAL lzma'), '/SOLID "lzma" 0 times'),
                                   ("no runtime", text.replace(runtime, ""), "kiln-runtime.zip 0 times"),
                                   ("two runtimes", text.replace(runtime, runtime * 2), "kiln-runtime.zip 2 times")):
            with self.subTest(name):
                self.nsi.write_text(changed, encoding="utf-8")
                r = self.run_wrapper()
                self.assertEqual(1, r.returncode)
                self.assertIn(why, r.stderr)
                self.assertIn("KILN_SETUP_STORE_RUNTIME=0", r.stderr)
                self.assertNotIn("real:", r.stdout)

    def test_never_runs_itself(self):
        for real in (WRAPPER, self.d / "missing"):
            r = self.run_wrapper(real=real)
            self.assertEqual(1, r.returncode)
            self.assertIn("does not name the real makensis", r.stderr)


class BuildScript(Base):
    """build-windows.sh with a stand-in for bun: which makensis Tauri would find."""
    def makensis(self, *args, **env):
        src = self.d / "src"
        shutil.copytree(LAUNCHER, src / "tools/launcher", dirs_exist_ok=True)
        (src / "launcher/node_modules").mkdir(parents=True, exist_ok=True)
        bun = self.real.parent / "bun"
        bun.write_text('#!/usr/bin/env bash\necho "tauri finds $(command -v makensis), real ${KILN_MAKENSIS:-}"\n'
                       'n=$CARGO_TARGET_DIR/x86_64-pc-windows-msvc/release; mkdir -p "$n/bundle/nsis"\n'
                       'echo x >"$n/bundle/nsis/K-setup.exe"; echo x >"$n/kiln-launcher.exe"\n')
        bun.chmod(0o755)
        runtime = self.d / "kiln-runtime-1.zip"
        runtime.write_bytes(b"x")
        r = subprocess.run(["bash", str(src / "tools/launcher/build-windows.sh"), "--python", "none", *(args or ("--runtime", str(runtime)))],
                           env={"PATH": f"{self.real.parent}:{os.environ['PATH']}", "HOME": str(self.d), "KILN_OUT": str(self.d / "out"),
                                "NSIS_PATH": str(self.d), **env}, capture_output=True, text=True, timeout=60)
        self.assertEqual(0, r.returncode, r.stderr)
        return next(l for l in r.stdout.splitlines() if l.startswith("tauri finds")), src / "tools/launcher/nsis-store-runtime/makensis"

    def test_the_stand_in_is_first_and_the_switch_takes_it_out(self):
        line, wrapper = self.makensis()
        self.assertEqual(f"tauri finds {wrapper}, real {self.real}", line)
        self.assertEqual(f"tauri finds {self.real}, real ", self.makensis(KILN_SETUP_STORE_RUNTIME="0")[0])
        self.assertEqual(f"tauri finds {self.real}, real ", self.makensis("--runtime", "none")[0])


@unittest.skipUnless(shutil.which("makensis") and shutil.which("7z"), "needs makensis and 7z")
class RealSetup(Base):
    def test_a_setup_with_the_runtime_stored_unpacks_to_the_same_files(self):
        blob = b"runtime " * 40_000  # (what LZMA would make small: it is there whole only when it was left alone)
        (self.d / "dist").mkdir()
        (self.d / "dist/kiln-runtime-1.zip").write_bytes(blob)
        (self.d / "LICENSE").write_text("licence " * 20_000)
        (self.d / "x.txt").write_text("python " * 20_000)
        r = self.run_wrapper("-V2", real=shutil.which("makensis"))
        self.assertEqual(0, r.returncode, r.stdout + r.stderr)
        setup = (self.d / "out.exe").read_bytes()
        self.assertIn(blob, setup)  # as it is
        self.assertLess(len(setup), len(blob) + 150_000)  # the others are still compressed
        subprocess.run(["7z", "x", "-y", "-bso0", "-bsp0", "-oy", "out.exe"], cwd=self.d, check=True)
        self.assertEqual(blob, (self.d / "y/runtime/kiln-runtime.zip").read_bytes())
        self.assertEqual("licence " * 20_000, (self.d / "y/LICENSE.txt").read_text())
        self.assertEqual("python " * 20_000, (self.d / "y/python/x.txt").read_text())


if __name__ == "__main__":
    unittest.main()

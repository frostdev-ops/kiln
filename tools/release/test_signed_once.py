#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Other people's files in the Windows setups are signed once per version of theirs (tools/release/lib/signed-once.sh,
authenticode.sh sign and sign-once). The account, the signer and osslsigncode are stand-ins: no key, no network.
Run: python3 -I tools/release/test_signed_once.py"""
import os, re, subprocess, tempfile, unittest
from pathlib import Path
HERE = Path(__file__).resolve().parent
PYTHON = [n + ".dll" for n in ("libcrypto-3", "libffi-8", "libssl-3", "libtommath", "python3", "python314", "sqlite3", "vcruntime140",
                               "vcruntime140_1")] + ["python.exe", "pythonw.exe"]
PLUGINS = ["NSISdl.dll", "StartMenu.dll", "System.dll", "nsDialogs.dll"]


class Base(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="signed-once-")
        self.addCleanup(tmp.cleanup)
        self.d = Path(os.path.realpath(tmp.name))
        for n in ("bin", "home", "run", "calls"):
            (self.d / n).mkdir()
        self.tool("curl", 'echo \'{"access_token": "none"}\'')
        # each call: a file with the names it signed. A signature is a line at the end, another one each time
        self.tool("jsign", 'while [[ $1 == --* ]]; do case $1 in --replace) shift ;; *) shift 2 ;; esac; done\n'
                  '[[ ! -e $T/fail ]] || exit 1\nc=$(mktemp "$T/calls/XXXXXX")\n'
                  'for f in "$@"; do basename "$f" >>"$c"; echo "signature $RANDOM$RANDOM" >>"$f"; done')
        self.tool("osslsigncode", '[[ ! -e $T/bad ]] && grep -q "^signature" "$3"')
        self.account("one")

    def tool(self, name, text):
        p = self.d / "bin" / name
        p.write_text("#!/usr/bin/env bash\n" + text + "\n")
        p.chmod(0o755)

    def account(self, profile):
        (self.d / "account.env").write_text("".join(f"{k}=x\n" for k in (
            "AZURE_TENANT_ID", "AZURE_CLIENT_ID", "AZURE_CLIENT_SECRET", "AZURE_SIGNING_ENDPOINT", "AZURE_SIGNING_ACCOUNT"))
            + f"AZURE_SIGNING_PROFILE={profile}\n")

    def sh(self, *args, ok=True, **env):
        r = subprocess.run(["bash", str(HERE / "authenticode.sh"), *map(str, args)], capture_output=True, text=True, timeout=60,
                           env={"PATH": f"{self.d}/bin:{os.environ['PATH']}", "HOME": str(self.d / "home"), "T": str(self.d),
                                "XDG_RUNTIME_DIR": str(self.d / "run"), "KILN_AUTHENTICODE_ENV": str(self.d / "account.env"), **env})
        if ok:
            self.assertEqual(0, r.returncode, r.stderr)
        return r

    def calls(self):
        """The signer's calls so far: how many files each had."""
        got = [len(p.read_text().split()) for p in (self.d / "calls").iterdir()]
        for p in (self.d / "calls").iterdir():
            p.unlink()
        return sorted(got)

    def file(self, rel, text="bytes\n"):
        p = self.d / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text)
        return p

    def kept(self):
        return sorted((self.d / "home/.cache/kiln-release/signed").glob("*/*"))


class Kept(Base):
    ROOT = "src/.cache/python-win-x64/root/"

    def test_a_second_time_gives_the_same_bytes_and_asks_nobody(self):
        f = self.file(self.ROOT + "python3.dll")
        self.sh("sign", f)
        signed = f.read_text()
        self.assertEqual([1], self.calls())
        self.file(self.ROOT + "python3.dll")          # unpacked again for the next setup
        self.assertIn("was signed before", self.sh("sign", f).stdout)
        self.assertEqual((signed, []), (f.read_text(), self.calls()))
        self.file(self.ROOT + "python3.dll", "a new version\n")
        self.sh("sign", f)
        self.assertEqual([1], self.calls())
        self.assertIn("a new version", f.read_text())

    def test_kilns_own_files_are_signed_every_time(self):
        for _ in range(2):
            self.sh("sign", self.file("release/kiln-launcher.exe"), self.file("nsis/x64/other/a.dll"))
            self.assertEqual([1, 1], self.calls())
        self.assertEqual([], self.kept())

    def test_only_what_is_missing_is_signed(self):
        a, b = self.file("new/a.dll", "a\n"), self.file("new/b.dll", "b\n")
        self.sh("sign-once", a)
        self.calls()
        self.file("new/a.dll", "a\n")
        self.sh("sign-once", a, b)
        self.assertEqual([1], self.calls())
        self.assertTrue(all("signature" in p.read_text() for p in (a, b)))

    def test_a_damaged_kept_file_is_never_used(self):
        f = self.file("new/a.dll")
        self.sh("sign-once", f)
        self.calls()
        self.kept()[0].write_text("damaged\n")
        self.file("new/a.dll")
        r = self.sh("sign-once", f)
        self.assertIn("is damaged", r.stderr)
        self.assertEqual([1], self.calls())
        self.assertRegex(f.read_text(), r"^bytes\nsignature \d+\n$")
        self.assertEqual(1, len(self.kept()))

    def test_another_account_and_the_switch_sign_again(self):
        f = self.file("new/a.dll")
        self.sh("sign-once", f)
        self.calls()
        self.account("two")
        self.sh("sign-once", self.file("new/a.dll"))
        self.assertEqual([1], self.calls())
        self.sh("sign-once", self.file("new/a.dll"), KILN_SIGN_ONCE="0")
        self.assertEqual([1], self.calls())

    def test_nothing_is_kept_of_a_signature_that_failed_or_does_not_verify(self):
        (self.d / "bad").touch()
        self.assertIn("not kept for the next time", self.sh("sign-once", self.file("new/a.dll")).stderr)
        (self.d / "bad").unlink()
        (self.d / "fail").touch()
        self.assertNotEqual(0, self.sh("sign-once", self.file("new/a.dll"), self.file("new/b.dll"), ok=False).returncode)
        self.assertEqual([], self.kept())


class Release(Base):
    """The calls of one release: release.sh's own step, then Tauri's file by file (as 0.2.0-dev.33.33's were recorded)."""
    def release(self, **env):
        root, nsis = self.d / "work/src/.cache/python-win-x64/root", self.d / "nsis-3"
        def unpack():
            for n in PYTHON:
                self.file(root / n, f"python {n}\n")
        unpack()
        self.file(root / "_ssl.pyd")                   # not one that Tauri signs
        for n in PLUGINS:
            self.file(nsis / "Plugins/x86-unicode" / n, f"nsis {n}\n")
        text = (HERE / "release.sh").read_text()
        start = text.index("if ((signing && !skip_windows)) && [[ ${KILN_SIGN_ONCE:-} != 0")
        r = subprocess.run(["bash", "-c", "set -euo pipefail\nstep() { :; }\ndeclare -A plan=()\n" + text[start:text.index("\nfi\n", start) + 4]],
                           env={"PATH": f"{self.d}/bin:{os.environ['PATH']}", "HOME": str(self.d / "home"), "T": str(self.d),
                                "XDG_RUNTIME_DIR": str(self.d / "run"), "KILN_AUTHENTICODE_ENV": str(self.d / "account.env"),
                                "here": str(HERE), "src": str(self.d / "work/src"), "work": str(self.d / "work"), "log": "/dev/null",
                                "signing": "1", "skip_windows": "0", "NSIS_PATH": str(nsis), **env},
                           capture_output=True, text=True, timeout=60)
        self.assertEqual(0, r.returncode, r.stderr)
        rel = "work/cargo/x86_64-pc-windows-msvc/release/"
        plugins = rel + "nsis/x64/Plugins/x86-unicode/"
        setups = []
        for kind in ("direct", "nexus"):
            unpack()
            self.sh("sign", self.file(rel + "kiln-launcher.exe", kind), **env)
            for n in PYTHON:
                self.sh("sign", root / n, **env)
            for n in PLUGINS:
                self.sh("sign", self.file(plugins + n, f"nsis {n}\n"), **env)
            self.sh("sign", self.file(plugins + "additional/nsis_tauri_utils.dll", "utils\n"), **env)
            setups.append({n: (root / n).read_text() for n in PYTHON} | {n: (self.d / plugins / n).read_text() for n in PLUGINS})
            self.sh("sign", self.file("makensisAAAAAA", "uninstaller " + kind), **env)
            self.sh("sign", self.file(rel + "bundle/nsis/K-setup.exe", "setup " + kind), **env)
        for files in setups:
            for n, text in files.items():
                self.assertRegex(text, r"^\w+ %s\nsignature \d+\n$" % re.escape(n))
        if not env:
            self.assertEqual(*setups)
        return self.calls()

    def test_the_number_of_calls(self):
        # soundcook's helper is one more: 8 at most
        first = self.release()
        self.assertEqual((7, 15), (first.count(1), sum(n for n in first if n > 1)), first)
        self.assertEqual([1] * 6, self.release())               # the next release of the same Python and NSIS
        before = self.release(KILN_SIGN_ONCE="0")
        self.assertEqual([1] * 38, before)                      # as it was


if __name__ == "__main__":
    unittest.main()

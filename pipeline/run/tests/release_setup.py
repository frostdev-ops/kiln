# SPDX-License-Identifier: MIT
"""setup-sign.py: what Tauri gets in the place of a signature, and that nothing without one goes into a setup unseen."""
import hashlib
import json
import os
import subprocess
import sys
import tempfile
import unittest

SCRIPT = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "setup-sign.py")
FREE, SETUP = b"__TAURI_BUNDLE_TYPE_VAR_UNK", b"__TAURI_BUNDLE_TYPE_VAR_NSS"


def sha(data):
    return hashlib.sha256(data).hexdigest()


class SetupSign(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="setup-test-")
        self.addCleanup(tmp.cleanup)
        self.t = tmp.name
        self.step("sign-setup-parts", {"plugins/System.dll": b"system", "python/python.exe": b"python"})
        self.step("sign-setup-files", {"direct/kiln-launcher.exe": b"direct", "nexus/kiln-launcher.exe": b"nexus",
                                       "direct/uninstall.exe": b"gone", "nexus/uninstall.exe": b"gone too"})
        self.put("log", b"")

    def put(self, path, data):
        os.makedirs(os.path.dirname(f"{self.t}/{path}"), exist_ok=True)
        with open(f"{self.t}/{path}", "wb") as f:
            f.write(data)
        return f"{self.t}/{path}"

    def read(self, path):
        with open(f"{self.t}/{path}", "rb") as f:
            return f.read()

    def step(self, name, files):
        rows = []
        for path, data in files.items():
            self.put(f"dep/{name}/signed/{path}", data + b" signed")
            rows.append(json.dumps({"path": path, "in": sha(data), "out": sha(data + b" signed")}))
        self.put(f"dep/{name}/signed.jsonl", "\n".join(rows).encode() + b"\n")

    def run_(self, *args, **env):
        r = subprocess.run([sys.executable, SCRIPT, *args], capture_output=True, text=True, env={
            **os.environ, "KILN_SETUP_SIGNED": f"{self.t}/dep", "KILN_SETUP_LOG": f"{self.t}/log", "SOURCE_DATE_EPOCH": "1700000000", **env})
        return r.returncode, r.stdout + r.stderr

    def sign(self, word, name, data):
        path = self.put(f"tauri/{name}", data)
        code, text = self.run_(word, path, KILN_SETUP_UNINSTALLER=f"{self.t}/kept/uninstall.exe")
        self.assertEqual(0, code, text)
        return self.read(f"tauri/{name}")

    def test_mark(self):
        a, b = self.put("in.exe", b"MZ.." + FREE + b".."), f"{self.t}/new/out.exe"
        self.assertEqual(0, self.run_("mark", a, b)[0])
        self.assertEqual(b"MZ.." + SETUP + b"..", self.read("new/out.exe"))
        for data, times in ((b"MZ" + SETUP, 0), (b"MZ" + FREE * 2, 2)):
            code, text = self.run_("mark", self.put("in.exe", data), b)
            self.assertEqual(1, code)
            self.assertIn(f"{times} times, not once", text)

    def test_a_whole_setup(self):
        for name, data in (("kiln-launcher.exe", b"direct"), ("python.exe", b"python"), ("System.dll", b"system"), ("makensisAb12xZ", b"gone")):
            self.assertEqual(data + b" signed", self.sign("setup", name, data))
        self.assertEqual(1700000000, os.stat(f"{self.t}/tauri/python.exe").st_mtime)
        self.assertEqual(b"the setup", self.sign("setup", "Kiln Launcher_1_x64-setup.exe", b"the setup"))
        code, text = self.run_("all", "direct")
        self.assertEqual((0, "4 signed files are in the direct setup\n"), (code, text))

    def test_a_signed_file_that_is_not_in_the_setup(self):
        self.sign("setup", "kiln-launcher.exe", b"direct")
        self.sign("setup", "python.exe", b"python")
        code, text = self.run_("all", "direct")
        self.assertEqual(1, code)
        for part in ("plugins/System.dll", "direct/uninstall.exe"):
            self.assertIn(part, text)
        self.assertNotIn("nexus/", text)

    def test_unknown_bytes_end_the_build(self):
        for word, name in (("setup", "makensisAb12xZ"), ("setup", "kiln-launcher.exe"), ("setup", "new.dll"), ("uninstaller", "new.dll")):
            with self.subTest(f"{word} {name}"):
                path = self.put(f"tauri/{name}", b"other bytes")
                code, text = self.run_(word, path)
                self.assertEqual(1, code)
                self.assertIn(f"REFUSED: Tauri wants a signature for {path} (SHA-256 {sha(b'other bytes')})", text)
                self.assertEqual(b"", self.read("log"))

    def test_the_setup_made_for_its_uninstaller(self):
        self.assertEqual(b"system signed", self.sign("uninstaller", "System.dll", b"system"))
        self.assertEqual(b"system signed", self.sign("uninstaller", "System.dll", b"system signed"), "it was put in place before")
        self.assertEqual(b"empty", self.sign("uninstaller", "kiln-launcher.exe", b"empty"))
        self.assertEqual(b"new uninstaller", self.sign("uninstaller", "makensisAb12xZ", b"new uninstaller"))
        self.assertEqual(b"new uninstaller", self.read("kept/uninstall.exe"))

    def test_the_folders_in_one_order(self):
        script = 'Section\r\n    CreateDirectory "$INSTDIR\\runtime"\r\n    CreateDirectory "$INSTDIR\\python"\r\n    File x\r\nCreateDirectory "$INSTDIR\\a"\r\n'
        self.assertEqual(0, self.run_("makensis", "/bin/true", "-V2", self.put("x.nsi", script.encode()))[0])
        self.assertEqual(script.replace("runtime", "?").replace("python", "runtime").replace("?", "python"), self.read("x.nsi").decode())

    def test_a_signing_step_whose_files_are_not_all_there(self):
        os.remove(f"{self.t}/dep/sign-setup-parts/signed/python/python.exe")
        code, text = self.run_("setup", self.put("tauri/x.dll", b"x"))
        self.assertEqual(1, code)
        self.assertIn("names a file that is not there: python/python.exe", text)

    def test_without_a_signing_step(self):
        code, text = self.run_("setup", self.put("tauri/x.dll", b"x"), KILN_SETUP_SIGNED=f"{self.t}/tauri")
        self.assertEqual(1, code)
        self.assertIn("no signing step before this one", text)


if __name__ == "__main__":
    unittest.main()

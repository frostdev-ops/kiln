# SPDX-License-Identifier: MIT
"""The checks on the finished files (pipeline/run/check-*.sh) against a small made-up release folder, with one fault planted per check."""
import hashlib
import io
import json
import os
import shutil
import subprocess
import tarfile
import tomllib
import unittest
import zipfile

from tests.made_up import PIPE, MadeUp

KILN = os.path.dirname(os.path.dirname(PIPE))
V = "1.2.3-dev.4"
KILNCTL = f'''#!/bin/sh
[ "$1" = --version ] && {{ echo "kilnctl {V}"; exit; }}
[ "$1 $2" = "bundle verify" ] || exit 9
exec python3 -c 'import hashlib, sys, zipfile
z = zipfile.ZipFile(sys.argv[1])
for name, h in (l.split() for l in z.read("manifest").decode().splitlines()):
    if hashlib.sha256(z.read(name)).hexdigest() != h: sys.exit(name + ": not what the manifest says")' "$3"
'''


def deb(path, version, program):
    def tar(files):
        out = io.BytesIO()
        with tarfile.open(fileobj=out, mode="w:gz") as t:
            for name, data in files:
                m = tarfile.TarInfo(name)
                m.size, m.mode = len(data), 0o755
                t.addfile(m, io.BytesIO(data))
        return out.getvalue()
    control = f"Package: kiln-launcher\nVersion: {version}\nArchitecture: amd64\nDescription: made up\n".encode()
    with open(path, "wb") as f:
        f.write(b"!<arch>\n")
        for name, data in (("debian-binary", b"2.0\n"), ("control.tar.gz", tar([("./control", control)])), ("data.tar.gz", tar([("./usr/bin/kiln-launcher", program)]))):
            f.write(f"{name:<16}{0:<12}{0:<6}{0:<6}{100644:<8}{len(data):<10}`\n".encode() + data + b"\n" * (len(data) % 2))


class TheFiveChecks(MadeUp):
    ALL = {"check-sums", "check-deb-direct", "check-bundle", "check-cli", f"check-glibc/linux/kiln-launcher_{V}_amd64.deb", "check-glibc-rest"}

    @classmethod
    def setUpClass(cls):
        import tempfile
        cls.shared = tempfile.TemporaryDirectory(prefix="pipe-test-")
        cls.addClassCleanup(cls.shared.cleanup)
        src, exe = f"{cls.shared.name}/x.cpp", f"{cls.shared.name}/x"
        with open(src, "w", encoding="ascii") as f:
            f.write('#include <cstdio>\nint main() { puts("x"); }\n')
        subprocess.run(["g++", src, "-o", exe], check=True)
        with open(exe, "rb") as f:
            cls.program = f.read()
        cls.newer = cls.program.replace(b"GLIBC_2.34", b"GLIBC_2.64")  # the same program, as if built where glibc is newer
        assert cls.newer != cls.program, "the compiler's programs do not name GLIBC_2.34 here"

    def setUp(self):
        super().setUp()
        with open(f"{KILN}/pipeline/steps.toml", "rb") as f:
            doc = tomllib.load(f)
        asked = doc["target"]["release-checks"]
        wanted = {n: doc["step"][n] for n in asked["steps"] if n in {s.split("/")[0] for s in self.ALL}}
        lines = ["schema = 1", "[settings]", 'unnamed_paths = "off"', "[input.release]", 'why = "x"', "[target.release-checks]", 'why = "x"',
                 f"steps = {json.dumps(list(wanted))}"]
        files = set()
        wanted["check-glibc"]["discover"] = ["release:**/*.deb"]  # there is no made-up AppImage
        for name, e in wanted.items():
            lines += [f"[step.{name}]", *(f"{k} = {json.dumps(v, ensure_ascii=False)}" for k, v in e.items())]
            files |= {e["run"].split()[0], *(p for p in e["src"] if ":" not in p)}
        self.write("pipeline/steps.toml", "\n".join(lines) + "\n")
        for p in files:
            os.makedirs(os.path.dirname(f"{self.repo}/{p}"), exist_ok=True)
            shutil.copy(f"{KILN}/{p}", f"{self.repo}/{p}")
        self.commit()
        self.rel = f"{self.home}/release"
        for d in ("linux", "runtime", "sdk/library-check", "samples", "windows"):
            os.makedirs(f"{self.rel}/{d}")
        deb(f"{self.rel}/linux/kiln-launcher_{V}_amd64.deb", V, self.program)
        self.put("runtime/kilnctl", KILNCTL.encode(), 0o755)
        self.put("sdk/kiln", f'#!/bin/sh\necho "kiln {V}"\n'.encode(), 0o755)
        self.put("sdk/library-check/Kiln.LibraryCheck", self.program, 0o755)
        self.put("samples/hello.txt", b"hello\n")
        self.put("windows/newer.elf", self.newer)  # not looked at: nothing for Linux is in windows/
        self.runtime(b"a" * 1000)
        self.sums()

    def runtime(self, text):
        with zipfile.ZipFile(f"{self.rel}/runtime/kiln-runtime-{V}.zip", "w") as z:
            z.writestr("kiln/a.txt", text)
            z.writestr("manifest", f"kiln/a.txt {hashlib.sha256(b'a' * 1000).hexdigest()}\n")

    def put(self, path, data, mode=0o644):
        with open(f"{self.rel}/{path}", "wb") as f:
            f.write(data)
        os.chmod(f"{self.rel}/{path}", mode)

    def sums(self):
        subprocess.run(["python3", "-I", f"{KILN}/tools/release/lib/release.py", "sums", self.rel], check=True)

    def red(self, expected, needle):
        r = self.pipe("run", "release-checks", "--input", f"release={self.rel}", "--has", "7z", "--has", "unsquashfs", want=1 if expected else 0)
        d = json.loads(self.pipe("status", "--json", want=0).stdout)
        self.assertEqual(self.ALL, {s["step"] for s in d["steps"]})
        self.assertEqual(set(expected), {s["step"] for s in d["steps"] if s.get("verdict") != "PASS"}, r.stdout)
        for s in expected:
            self.assertIn(needle, self.pipe("log", s, want=0).stdout)
        return r.stdout

    def test_a_good_folder(self):
        before = {p: os.stat(os.path.join(b, p)).st_mtime_ns for b, _, f in os.walk(self.rel) for p in f}
        out = self.red([], "")
        for line in ("SHA256SUMS matches the folder", "deb control and files (dpkg-deb -I/-c equivalent)", "kilnctl bundle verify on the runtime zip",
                     "kilnctl and kiln --version (Linux)", "every Linux ELF needs glibc 2.35 at most (objdump -p requirements, archives unpacked)"):
            self.assertEqual(1, out.count(f"PASS  {line}\n"), out)
        self.assertEqual(before, {p: os.stat(os.path.join(b, p)).st_mtime_ns for b, _, f in os.walk(self.rel) for p in f})

    def test_sums_a_changed_file(self):
        self.put("samples/hello.txt", b"jello\n")
        self.red(["check-sums"], "samples/hello.txt: differs")

    def test_sums_a_file_nobody_listed(self):
        self.put("samples/extra.txt", b"x")
        self.red(["check-sums"], "samples/extra.txt: in the folder, not listed")

    def test_deb_of_another_version(self):
        deb(f"{self.rel}/linux/kiln-launcher_{V}_amd64.deb", "1.2.2", self.program)
        self.sums()
        self.red(["check-deb-direct"], "Version '1.2.2', expected '1.2.3-dev.4'")

    def test_a_runtime_that_is_not_what_its_manifest_says(self):
        self.runtime(b"b" * 1000)
        self.sums()
        self.red(["check-bundle"], "kiln/a.txt: not what the manifest says")

    def test_a_damaged_runtime_zip(self):
        path = f"{self.rel}/runtime/kiln-runtime-{V}.zip"
        with open(path, "rb") as f:
            data = f.read()
        with open(path, "wb") as f:
            f.write(data.replace(b"a" * 100, b"a" * 99 + b"b", 1))
        self.sums()
        self.red(["check-bundle", "check-glibc-rest"], "kiln/a.txt")  # the glibc check unpacks it too

    def test_a_program_that_says_something_else(self):
        self.put("sdk/kiln", b"#!/bin/sh\necho 'error while loading shared libraries'\n", 0o755)
        self.sums()
        self.red(["check-cli"], "expected 'kilnctl …' and 'kiln …'")

    def test_a_program_for_a_newer_glibc(self):
        self.put("sdk/library-check/Kiln.LibraryCheck", self.newer, 0o755)
        self.sums()
        self.red(["check-glibc-rest"], "sdk/library-check/Kiln.LibraryCheck: needs GLIBC_2.64")

    def test_a_program_for_a_newer_glibc_inside_the_deb(self):
        deb(f"{self.rel}/linux/kiln-launcher_{V}_amd64.deb", V, self.newer)
        self.sums()
        self.red([f"check-glibc/linux/kiln-launcher_{V}_amd64.deb"], "usr/bin/kiln-launcher: needs GLIBC_2.64")


if __name__ == "__main__":
    unittest.main()

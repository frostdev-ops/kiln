# SPDX-License-Identifier: MIT
"""The seal, with real containers of the build image. Skipped, and says so, on a machine without the image."""
import collections
import json
import os
import re
import signal
import subprocess
import sys
import tempfile
import textwrap
import threading
import time
import unittest

PIPE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "../../../tools/pipe")
if PIPE not in sys.path:
    sys.path.insert(0, PIPE)
import execute  # noqa: E402
import seal as seals  # noqa: E402
from formats import PipeError  # noqa: E402

Step = collections.namedtuple("Step", "name run src kind")
REPOSITORY = {"run.sh", "a.txt", "docs/other.txt", "native/include/kiln/x.h", "sub/rust-toolchain.toml"}

try:
    SEAL, WHY = seals.Seal(REPOSITORY), ""
except PipeError as e:
    SEAL, WHY = None, str(e)


def processes(marker):
    """The processes of this machine, in containers too, whose command line holds the marker."""
    out = []
    for pid in filter(str.isdigit, os.listdir("/proc")):
        try:
            with open(f"/proc/{pid}/cmdline", "rb") as f:
                if marker.encode() in f.read() and int(pid) != os.getpid():
                    out.append(pid)
        except OSError:
            pass
    return out


def containers(step):
    return subprocess.run(["docker", "ps", "-aq", "--filter", f"label=kiln.step={step}"], check=True, capture_output=True, text=True).stdout.split()


def wait(what, seconds=15):
    until = time.monotonic() + seconds
    while not (got := what()) and time.monotonic() < until:
        time.sleep(0.05)
    return got


class Case:
    """One made-up step: its script, its files, what it may use."""

    def __init__(self, tmp, script, files=None, src=None, name=None, **limits):
        self.tmp, self.name = tmp, name or f"t{os.urandom(4).hex()}"
        files = {"run.sh": "#!/bin/bash\n" + textwrap.dedent(script), **(files or {})}
        for d in ("src", "dep", "in", "out", "tmp", "home"):
            os.makedirs(f"{tmp}/{d}")
        for path, text in files.items():
            os.makedirs(os.path.dirname(f"{tmp}/src/{path}"), exist_ok=True)
            with open(f"{tmp}/src/{path}", "w", encoding="utf-8") as f:
                f.write(text)
        os.chmod(f"{tmp}/src/run.sh", 0o755)
        self.step = Step(self.name, ("run.sh",), tuple(sorted(src if src is not None else files)), "build")
        self.view = execute.View(f"{tmp}/src", f"{tmp}/dep", f"{tmp}/in")
        self.out = f"{tmp}/out"
        self.limits = execute.Limits(**{**dict(cores=2, ram_gb=1, limit_s=60, env={"LANG": "C.UTF-8", "TZ": "UTC"}, caches={}, log=f"{tmp}/log.txt",
                                               tmp=f"{tmp}/tmp", home=f"{tmp}/home", report=f"{tmp}/report.json", stop=threading.Event()), **limits})

    def run(self, seal=None):
        return (seal or SEAL).run_step(self.step, self.view, self.out, self.limits)

    @property
    def log(self):
        with open(self.limits.log, encoding="utf-8") as f:
            return f.read()

    def read(self, name):
        with open(f"{self.tmp}/{name}", encoding="utf-8") as f:
            return f.read()


class Sealed(unittest.TestCase):
    def setUp(self):
        if WHY:
            self.skipTest(WHY)

    def case(self, script, *args, **kw):
        tmp = tempfile.TemporaryDirectory(prefix="seal-test-", ignore_cleanup_errors=True)
        self.addCleanup(tmp.cleanup)
        c = Case(f"{os.path.realpath(tmp.name)}/c", script, *args, **kw)
        self.addCleanup(lambda: self.assertEqual([], containers(c.name), "a container is left"))
        return c

    def ended(self, c, why, exit=None, **more):
        e = c.run()
        self.assertEqual((why, exit), (e.why, e.exit), f"{e}\n{c.log}")
        for k, v in more.items():
            self.assertEqual(v, getattr(e, k), f"{e}\n{c.log}")
        return e


class View(Sealed):
    def test_it_sees_its_files_and_nothing_else_and_can_write_only_its_outputs(self):
        os.environ["SECRET_OF_OURS"] = "x"
        self.addCleanup(os.environ.pop, "SECRET_OF_OURS")
        c = self.case("""
            find /k/src /k/dep /k/in -type f | sort >$PIPE_OUT/seen
            for f in /k/src/new /k/dep/new /k/in/new /new /usr/new /var/tmp/new; do ! touch $f 2>/dev/null || echo "wrote $f"; done
            chmod 777 /k/src/a.txt 2>/dev/null && echo "changed a mode"
            echo cached >>$PIPE_CACHE/obj/x; touch $HOME/h $TMPDIR/t
            { id -un; pwd; hostname; env | cut -d= -f1 | sort | tr '\\n' ' '; echo; echo "$PATH"; ls /sys/class/net; } >$PIPE_OUT/me
            """, {"a.txt": "a"}, env={"LANG": "C.UTF-8", "TZ": "UTC", "PATH": "/nowhere", "PIPE_STEP": "s"})
        os.makedirs(f"{c.tmp}/dep/first")
        os.makedirs(f"{c.tmp}/cache")
        with open(f"{c.tmp}/dep/first/lib", "w", encoding="ascii"):
            pass
        c.limits.caches = {"obj": f"{c.tmp}/cache"}
        self.ended(c, "exit", 0, left=0)
        self.assertEqual("", c.log)
        self.assertEqual(["/k/dep/first/lib", "/k/src/a.txt", "/k/src/run.sh"], c.read("out/seen").split())
        self.assertEqual("cached\n", c.read("cache/x"))
        user, folder, host, names, path, *net = c.read("out/me").splitlines()
        self.assertEqual(("/k/src", "kiln", ["lo"]), (folder, host, net))
        self.assertEqual("root" if os.getuid() == 0 else "kiln", user)
        self.assertNotIn("/nowhere", path)
        self.assertNotIn("SECRET_OF_OURS", names)
        s = os.stat(f"{c.tmp}/out/me")
        self.assertEqual((os.getuid(), os.getgid()), (s.st_uid, s.st_gid))

    def test_only_a_step_that_may_has_a_network(self):
        c = self.case("ls /sys/class/net | grep -v lo", net=True)
        self.ended(c, "exit", 0)

    def test_the_report_keeps_what_the_step_said_and_gets_the_images_tools(self):
        c = self.case("""echo '{"message": "m", "facts": {"a": 1}}' >$PIPE_REPORT""")
        self.ended(c, "exit", 0)
        said = json.loads(c.read("report.json"))
        self.assertEqual(("m", 1), (said["message"], said["facts"]["a"]))
        self.assertEqual(SEAL.versions, said["facts"]["tools"])
        for tool in ("clang-cl", "lld", "rust-linux", "rust-windows", "rust-enshwick", "dotnet", "msvc-crt", "windows-sdk", "nsis", "node", "bun"):
            self.assertRegex(said["facts"]["tools"][tool], r"^\d+\.\d+", tool)
        c = self.case("printf '{torn' >$PIPE_REPORT")  # the engine says what is wrong with it
        self.ended(c, "exit", 0)
        self.assertEqual("{torn", c.read("report.json"))


class Undeclared(Sealed):
    def test_a_forgotten_file_is_named_in_the_log(self):
        c = self.case("cat a.txt docs/other.txt", {"a.txt": "a"})
        self.ended(c, "exit", 1, undeclared=())
        self.assertIn("seal: it could not read docs/other.txt: the repository has it, the step does not declare it", c.log)
        c = self.case("""printf '#include "kiln/x.h"\\n' >$TMPDIR/a.cpp; g++ -I native/include -c $TMPDIR/a.cpp -o $PIPE_OUT/a.o""")
        self.ended(c, "exit", 1)
        self.assertIn("it could not read kiln/x.h: the repository has native/include/kiln/x.h, which the step does not declare", c.log)

    def test_a_file_that_nobody_has_is_not_blamed_on_the_step(self):
        c = self.case("cat docs/never.txt", {"a.txt": "a"})
        self.ended(c, "exit", 1)
        self.assertNotIn("seal:", c.log)

    def test_with_everything_in_view_the_files_it_opens_are_known_for_certain(self):
        everything = {"a.txt": "a", "docs/other.txt": "o", "native/include/kiln/x.h": "", "sub/rust-toolchain.toml": ""}
        # by a child, from another folder, and the opening of a.txt is allowed; the last one is only looked at, not opened
        c = self.case("cat a.txt; (cd docs && python3 -c 'print(open(\"other.txt\").read())'); test -f native/include/kiln/x.h",
                      everything, src=["run.sh", "a.txt"])
        self.ended(c, "exit", 0, undeclared=("docs/other.txt",), left=0)
        c = self.case("cat docs/other.txt; exit 3", everything, src=["run.sh", "a.txt"])
        self.ended(c, "exit", 3, undeclared=())  # red for a reason of its own: said, but not made the verdict
        self.assertIn("seal: it also read, and does not declare: docs/other.txt", c.log)


class Ends(Sealed):
    """However a step ends, nothing of it is alive afterwards, and the engine knows why it ended."""

    def setUp(self):
        super().setUp()
        self.marker = f"98765{int.from_bytes(os.urandom(3))}"
        # two that try to stay: one in a session of its own, one whose parent has ended
        self.sleepers = f"setsid sleep {self.marker} & (sleep {self.marker} &) ; while [ $(ls /proc | grep -c '^[0-9]') -lt 5 ]; do sleep .05; done\n"
        self.addCleanup(lambda: self.assertEqual([], processes(self.marker), "a process is left"))

    def test_what_it_leaves_behind_is_counted_and_ended(self):
        self.ended(self.case(self.sleepers + "exit 0"), "exit", 0, left=2)
        self.assertEqual([], processes(self.marker))

    def test_what_it_leaves_behind_while_it_is_traced(self):
        c = self.case(self.sleepers + "exit 0", {"a.txt": ""}, src=["run.sh"])
        self.ended(c, "exit", 0, left=2)
        self.assertLess(c.limits.limit_s, 61)

    def test_stopped(self):
        c = self.case(self.sleepers + "wait; sleep 50")
        t = threading.Thread(target=lambda: (wait(lambda: len(processes(self.marker)) > 1), c.limits.stop.set()))
        t.start()
        e = self.ended(c, "stopped")
        t.join()
        self.assertEqual([], processes(self.marker))
        self.assertLess(e.wall_s, 20)

    def test_stopped_before_the_container_is_there(self):
        c = self.case("sleep 50")
        c.limits.stop.set()
        self.assertLess(self.ended(c, "stopped").wall_s, 20)

    def test_longer_than_its_limit(self):
        self.ended(self.case(self.sleepers + "sleep 50", limit_s=2), "limit")
        self.assertEqual([], processes(self.marker))

    @unittest.skipUnless(os.environ.get("PIPE_TEST_KERNEL"), "PIPE_TEST_KERNEL=1 runs it: the kernel ends a process for memory, "
                                                             "and a machine shared with others may take that for its own shortage")
    def test_more_memory_than_its_limit(self):
        e = self.ended(self.case("python3 -c 'x = bytearray(400 << 20); print(len(x))'", ram_gb=0.2), "memory")
        self.assertGreater(e.peak_mb, 100)
        e = self.ended(self.case("python3 -c 'x = bytearray(400 << 20); print(len(x))'", ram_gb=1), "exit", 0)
        self.assertGreater(e.peak_mb, 390)
        self.assertGreater(e.cpu_s, 0)

    def test_a_crash_and_a_script_that_cannot_start(self):
        self.ended(self.case("kill -SEGV $$"), "signal", None, signal=int(signal.SIGSEGV))
        c = self.case("exit 0")
        os.chmod(f"{c.tmp}/src/run.sh", 0o644)
        self.ended(c, "exit", 126)
        self.assertIn("enter: cannot start /k/src/run.sh: Permission denied", c.log)

    def test_a_full_disk_is_not_the_steps_fault(self):
        full, seals.FULL = seals.FULL, 1 << 62
        self.addCleanup(setattr, seals, "FULL", full)
        self.ended(self.case("exit 1"), "disk")
        self.ended(self.case("exit 0"), "exit", 0)

    def test_docker_refuses_or_somebody_kills_the_container(self):
        other = object.__new__(seals.Seal)
        other.__dict__.update(SEAL.__dict__, image="kiln-build:never")
        c = self.case("exit 0")
        e = c.run(other)
        self.assertEqual("machinery", e.why)
        self.assertRegex(e.note, "(?i)no such image|unable to find image")
        c = self.case(self.sleepers + "sleep 50")

        def kill():
            ids = wait(lambda: len(processes(self.marker)) > 1 and containers(c.name))
            subprocess.run(["docker", "kill", *ids], check=True, stdout=subprocess.DEVNULL)
        t = threading.Thread(target=kill)
        t.start()
        e = self.ended(c, "machinery")
        t.join()
        self.assertIn("killed from outside", e.note)

    def engine_dies(self, with_docker_run):
        c = self.case(self.sleepers + "sleep 50")
        code = f"""if 1:
            import sys; sys.path[:0] = [{PIPE!r}, {os.path.dirname(os.path.abspath(__file__))!r}]
            import threading, execute, seal, test_seal
            limits = execute.Limits(cores=1, ram_gb=1, limit_s=60, env={{}}, caches={{}}, log={c.limits.log!r}, tmp={c.limits.tmp!r},
                                    home={c.limits.home!r}, report={c.limits.report!r}, stop=threading.Event())
            view = execute.View({c.view.src!r}, {c.view.dep!r}, {c.view.inputs!r})
            seal.Seal().run_step(test_seal.Step({c.name!r}, ("run.sh",), ("run.sh",), "build"), view, {c.out!r}, limits)
            """
        p = subprocess.Popen([sys.executable, "-c", code])
        self.assertTrue(wait(lambda: len(processes(self.marker)) > 1), "the step never started")
        client = [int(x) for x in processes(f"kiln-{c.name}-")]
        self.assertEqual(1, len(client))
        p.kill()  # SIGKILL: it can clean up nothing
        if with_docker_run:
            os.kill(client[0], signal.SIGKILL)
        p.wait()
        self.assertTrue(wait(lambda: not processes(self.marker) and not containers(c.name)), "the step lives on without its engine")

    def test_the_engine_dies(self):
        self.engine_dies(with_docker_run=False)

    def test_the_engine_and_docker_run_die_together(self):
        self.engine_dies(with_docker_run=True)


class Rust(Sealed):
    def test_the_folders_own_pin_then_the_part_then_nothing(self):
        parts = {k.removeprefix("rust-"): v for k, v in SEAL.versions.items() if k.startswith("rust-")}
        self.assertNotEqual(parts["linux"], parts["windows"])
        c = self.case("""
            export RUSTUP_TOOLCHAIN=1.0.0
            KILN_RUST=linux rustc --version
            KILN_RUST=windows cargo --version
            cd sub/deeper && KILN_RUST=linux rustc --version
            """, {"sub/rust-toolchain.toml": f'[toolchain]\nchannel = "{parts["enshwick"]}"\n', "sub/deeper/x": ""})
        self.ended(c, "exit", 0)
        self.assertEqual([parts["linux"], parts["windows"], parts["enshwick"]], re.findall(r"^(?:rustc|cargo) (\S+)", c.log, re.M))
        for script, files, words in (("cargo --version", {}, "which Rust?"), ("KILN_RUST=mac cargo --version", {}, "KILN_RUST=mac is no part"),
                                     ("cd sub; cargo build", {"sub/rust-toolchain.toml": '[toolchain]\nchannel = "1.2.3"\n'},
                                      "wants Rust 1.2.3, which this image does not have")):
            with self.subTest(script=script):
                c = self.case(script, files)
                self.ended(c, "exit", 2)
                self.assertIn(words, c.log)


class Joined(Sealed):
    """The engine itself, as a person starts it, with a build step in the image."""

    def setUp(self):
        super().setUp()
        if not hasattr(execute.Engine, "_runner"):
            self.skipTest("the engine does not start its steps through the seal yet")
        sys.path.insert(1, os.path.join(PIPE, "tests"))
        import made_up
        self.m = made_up.MadeUp()
        self.m.setUp()
        self.addCleanup(self.m.doCleanups)
        self.m.steps("""
            [step.lib]
            run = "make.sh"
            src = ["a.cpp"]
            out = ["a.o"]
            kind = "build"
            ram_gb = 1
            why = "a library"
            [target.all]
            why = "all"
            steps = ["lib"]
            """)
        self.m.write("make.sh", """
            #!/bin/bash
            clang-cl --target=x86_64-pc-windows-msvc /nologo /c /Fo$PIPE_OUT/a.o a.cpp
            """)
        self.m.write("a.cpp", "#include \"a.h\"\nint a() { return A; }\n")
        self.m.write("a.h", "#define A 1\n")

    def pipe(self, want, **env):
        return self.m.pipe("run", "all", want=want, timeout=120, PIPE_SEAL="auto", **env).stdout

    def test_a_forgotten_input_is_broken_and_named_and_a_good_result_counts_everywhere(self):
        self.m.commit()
        said = self.pipe(4)
        self.assertIn("it reads what its src does not name: a.h", said)
        r = self.m.result("lib")
        self.assertEqual(("BROKEN", "docker", SEAL.digest), (r["verdict"], r["seal"], r["image"]))
        text = self.m.repo + "/pipeline/steps.toml"
        with open(text, encoding="utf-8") as f:
            steps = f.read()
        self.m.write("pipeline/steps.toml", steps.replace('["a.cpp"]', '["a.cpp", "a.h"]'))
        self.m.commit()
        self.pipe(0)
        r = self.m.result("lib")
        self.assertEqual(("PASS", "docker", None), (r["verdict"], r["seal"], r["reused_from"]))
        self.assertEqual(SEAL.versions, r["facts"]["tools"])
        self.pipe(0, PIPE_MACHINE="another")
        self.assertEqual("box", self.m.result("lib")["reused_from"]["machine"])


if __name__ == "__main__":
    unittest.main()

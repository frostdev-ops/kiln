# SPDX-License-Identifier: MIT
"""Store, keys, tree, result and journal, each alone."""
import json
import os
import threading
import time
import unittest

from tests.made_up import MadeUp
import formats
import graph
import keys
from formats import PipeError
from store import Store

KEY = "ab" * 32


class TheStore(MadeUp):
    def setUp(self):
        super().setUp()
        self.s = Store(self.store)

    def blob(self, sha):
        return f"{self.store}/blob/{sha[:2]}/{sha}"

    def test_bytes(self):
        sha = self.s.put_bytes(b"hello")
        self.assertEqual(b"hello", self.s.read(sha))
        self.assertEqual(sha, self.s.put_bytes(b"hello"))
        self.assertIsNone(self.s.get("0" * 64))
        self.assertEqual([], os.listdir(f"{self.store}/tmp"))

    def test_a_damaged_blob_is_a_miss(self):
        sha = self.s.put_bytes(b"hello")
        os.chmod(self.blob(sha), 0o644)
        with open(self.blob(sha), "wb") as f:
            f.write(b"jello")
        self.assertIsNone(Store(self.store).get(sha))
        self.assertIsNone(self.s.get(sha))
        self.s.put_bytes(b"hello")
        self.assertEqual(b"hello", self.s.read(sha))

    def test_results(self):
        a = self.s.put_bytes(b"#!/bin/sh\n")
        out = [{"path": "bin/x", "mode": "755", "sha256": a, "size": 10}, {"path": "y", "mode": "644", "sha256": a, "size": 10},
               {"path": "l", "mode": "link", "sha256": self.s.put_bytes(b"bin/x"), "size": 5}]
        r = formats.new_result(step="a/b", key=KEY, verdict="PASS", exit=0, outputs=out)
        self.s.put_result(r)
        self.assertEqual(r, self.s.result("a/b", KEY))
        self.assertIsNone(self.s.result("a", KEY))
        self.assertTrue(self.s.usable(r))
        to = f"{self.home}/dep"
        self.assertTrue(self.s.lay_out(r, to))
        self.assertEqual((0o555, 0o444), tuple(os.stat(f"{to}/{p}").st_mode & 0o777 for p in ("bin/x", "y")))
        self.assertEqual("bin/x", os.readlink(f"{to}/l"))
        os.unlink(self.blob(a))
        self.assertFalse(self.s.usable(r))
        self.assertFalse(self.s.lay_out(r, f"{self.home}/dep2"))

    def test_a_torn_or_foreign_record_is_a_miss(self):
        self.s.put_result(formats.new_result(step="a", key=KEY, verdict="PASS", exit=0))
        path = f"{self.store}/rec/a/{KEY}.json"
        with open(path, "rb") as f:
            text = f.read()
        for bad in (text[:40], text.replace(b'"schema": 1', b'"schema": 2'), text.replace(b'"step": "a"', b'"step": "b"')):
            self.assertNotEqual(text, bad)
            with open(path, "wb") as f:
                f.write(bad)
            self.assertIsNone(self.s.result("a", KEY))

    def test_another_format_is_refused(self):
        formats.write_atomic(f"{self.store}/format", b"2\n")
        with self.assertRaisesRegex(PipeError, "has format '2', this pipe knows 1"):
            Store(self.store)

    def test_looking_makes_nothing(self):
        s = Store(f"{self.home}/none", create=False)
        self.assertIsNone(s.get("0" * 64))
        self.assertEqual([], s.last("a"))
        self.assertFalse(os.path.exists(f"{self.home}/none"))

    def test_newest_first(self):
        for i, v in enumerate(("PASS", "FAIL", "PASS")):
            self.s.put_result(formats.new_result(step="a", key=f"{i}" * 64, verdict=v, exit=0 if v == "PASS" else 1))
            os.utime(f"{self.store}/rec/a/{str(i) * 64}.json", (1000 + i, 1000 + i))
        self.assertEqual(["2", "1", "0"], [r["key"][0] for r in self.s.last("a", 5)])
        self.assertEqual("0", self.s.last("a", 2, verdict="PASS")[1]["key"][0])

    def test_trim_takes_the_oldest_and_leaves_today(self):
        old = [self.s.put_bytes(bytes([i]) * 1000) for i in range(4)]
        for i, sha in enumerate(old):
            os.utime(self.blob(sha), (1000 + i, 1000))
        new = self.s.put_bytes(b"n" * 1000)
        formats.write_atomic(f"{self.store}/cap", b"0.0000025")  # 2,500 bytes
        self.assertEqual(3000, self.s.trim())
        self.assertEqual([None, None, None], [self.s.get(x) for x in old[:3]])
        self.assertTrue(self.s.get(old[3]) and self.s.get(new))
        formats.write_atomic(f"{self.store}/cap", b"0")
        self.assertTrue(self.s.trim() >= 0 and self.s.get(new))

    def test_many_writers(self):
        def work():
            s = Store(self.store)
            for i in range(60):
                sha = s.put_bytes(b"%d" % (i % 7))
                self.assertIsNotNone(s.get(sha))
                s.put_result(formats.new_result(step="a", key=KEY, verdict="PASS", exit=0, wall_s=float(i)))
                self.assertIsNotNone(s.result("a", KEY))
        found = []

        def guarded():
            try:
                work()
            except BaseException as e:  # noqa: BLE001
                found.append(e)
        threads = [threading.Thread(target=guarded) for _ in range(8)]
        [t.start() for t in threads]
        [t.join() for t in threads]
        self.assertEqual([], found)

    def test_a_lock_is_one_engines(self):
        fd = self.s.try_lock("a", KEY)
        self.assertIsNone(Store(self.store).try_lock("a", KEY))
        os.close(fd)
        fd = Store(self.store).try_lock("a", KEY)
        self.assertIsNotNone(fd)
        os.close(fd)


class TheResult(unittest.TestCase):
    def test_bad_records(self):
        good = formats.new_result(step="a", key=KEY, verdict="PASS", exit=0)
        for change, needle in (({"schema": 2}, "format 2"), ({"extra": 1}, "unknown field extra"), ({"verdict": "GREEN"}, "GREEN"),
                               ({"exit": 1}, "PASS with exit 1"), ({"digest": "0"}, "digest is not"), ({"key": "x"}, "key 'x'"),
                               ({"findings": [{"file": "x"}]}, "finding without a message"), ({"outputs": [{"path": "x"}]}, "output")):
            with self.subTest(change), self.assertRaisesRegex(PipeError, needle):
                formats.check_result({**good, **change})
        with self.assertRaisesRegex(PipeError, "no tries"):
            formats.check_result({k: v for k, v in good.items() if k != "tries"})
        formats.check_result({**good, "facts": [], "controls": []})

    def test_worst(self):
        self.assertEqual("FAIL", formats.worst(["PASS", "INFRA", "FAIL", "BROKEN"]))
        self.assertEqual("PASS", formats.worst([]))


class TheJournal(MadeUp):
    def test_a_torn_line(self):
        path = f"{self.home}/journal.jsonl"
        j = formats.Journal(path)
        j.write("end", step="a", key=KEY, verdict="PASS", wall_s=1.0, message="")
        j.close()
        with open(path, "ab") as f:
            f.write(b'{"schema":1,"t":"2026-')
        j = formats.Journal(path)
        j.write("done", verdict="PASS", exit=0, wall_s=1.0)
        j.close()
        self.assertEqual(["end", "done"], [e["ev"] for e in formats.Journal.read(path)])

    def test_only_known_lines(self):
        j = formats.Journal(f"{self.home}/journal.jsonl")
        with self.assertRaises(ValueError):
            j.write("finish", step="a")
        with self.assertRaises(ValueError):
            j.write("end", step="a")
        j.close()
        with open(f"{self.home}/journal.jsonl", "w", encoding="utf-8") as f:
            f.write('{"schema":2,"ev":"end"}\n')
        with self.assertRaisesRegex(PipeError, "journal format 2"):
            formats.Journal.read(f"{self.home}/journal.jsonl")


class TheTree(MadeUp):
    def setUp(self):
        super().setUp()
        self.write("a.txt", "a\n")
        self.write("run/x.sh", "#!/bin/sh\n")
        self.write(".gitignore", "*.log\n")
        self.commit()

    def tree(self):
        t = keys.Tree.of(self.repo)
        self.addCleanup(t.close)
        return t

    def test_clean(self):
        t = self.tree()
        self.assertFalse(t.dirty)
        self.assertEqual(self.git("rev-parse", "HEAD"), t.commit)
        self.assertEqual({"a.txt", "run/x.sh", ".gitignore"}, set(t.files))
        self.assertEqual("100755", t.files["run/x.sh"][0])

    def test_dirty_with_a_new_file_and_nothing_touched(self):
        before = self.tree()
        self.write("new.txt", "new\n")
        self.write("x.log", "ignored\n")
        self.write("a.txt", "changed\n")
        status = self.git("status", "--porcelain")
        objects = self.git("count-objects")
        t = self.tree()
        self.assertTrue(t.dirty)
        self.assertEqual({"a.txt", "run/x.sh", ".gitignore", "new.txt"}, set(t.files))
        self.assertNotEqual(before.files["a.txt"], t.files["a.txt"])
        self.assertEqual(b"new\n", t.read("new.txt"))
        self.assertEqual((status, objects), (self.git("status", "--porcelain"), self.git("count-objects")))
        t.export(f"{self.home}/view", ["new.txt", "run/x.sh"])
        self.assertEqual(["new.txt", "run"], sorted(os.listdir(f"{self.home}/view")))
        self.assertEqual(0o555, os.stat(f"{self.home}/view/run/x.sh").st_mode & 0o777)

    def test_a_linked_worktree(self):
        self.git("worktree", "add", "-q", f"{self.home}/second")
        with open(f"{self.home}/second/new.txt", "w", encoding="utf-8") as f:
            f.write("n")
        t = keys.Tree.of(f"{self.home}/second")
        self.addCleanup(t.close)
        self.assertTrue(t.dirty)
        self.assertIn("new.txt", t.files)

    def test_not_a_checkout(self):
        with self.assertRaisesRegex(PipeError, "is not in a git checkout"):
            keys.Tree.of(self.home)


class TheKey(MadeUp):
    STEP = dict(name="a", entry="a", where="", kind="build", run=("run/x.sh", "1"), why="", src=("a.txt", "run/x.sh"), deps=("d",),
                env=("SOME",), inputs=(("rel", ("f",)),))

    def setUp(self):
        super().setUp()
        self.write("a.txt", "a\n")
        self.write("run/x.sh", "#!/bin/sh\n")
        self.commit()
        os.makedirs(f"{self.home}/rel")
        self.fill("one")

    def fill(self, text):
        with open(f"{self.home}/rel/f", "w", encoding="utf-8") as f:
            f.write(text)

    def key(self, dep="0" * 64, some="x", image="i", **change):
        t = keys.Tree.of(self.repo)
        self.addCleanup(t.close)
        folder = keys.Folder("rel", f"{self.home}/rel")
        folder.hash(["f"])
        return keys.material(graph.Step(**{**self.STEP, **change}), t, {"rel": folder}, {"d": dep}, image=image, env={"SOME": some})

    def test_what_changes_it_and_what_does_not(self):
        first = self.key()
        same = {k: self.key(**{k: v}) for k, v in (("cores", 8), ("ram_gb", 9), ("limit_s", 5), ("why", "x"), ("cache", ("c",)))}
        self.assertEqual({first}, set(same.values()))
        other = [self.key(dep="1" * 64), self.key(some="y"), self.key(image="j"), self.key(run=("run/x.sh", "2")), self.key(out=("o",))]
        self.fill("two")
        other.append(self.key())
        self.write("a.txt", "b\n")
        other.append(self.key())
        self.write("run/x.sh", "#!/bin/sh\ntrue\n")
        other.append(self.key())
        os.chmod(f"{self.repo}/a.txt", 0o755)
        other.append(self.key())
        self.assertEqual(9, len({first, *other} - {first}))

    def test_a_commit_message_is_no_input(self):
        first = self.key()
        self.commit("only words")
        self.assertEqual(first, self.key())
        stamped = self.key(stamp=True)
        self.commit("more words")
        self.assertNotEqual(stamped, self.key(stamp=True))

    def test_the_format_is_fixed(self):
        """This key must never change by accident: every stored result would be lost. A wanted change raises KEY_SCHEMA."""
        doc = json.loads(self.key())
        self.assertEqual({"schema", "step", "run", "script", "out", "src", "inputs", "deps", "image", "env", "sha256", "stamp"}, set(doc))
        self.assertEqual(["f", "644", "7692c3ad3540bb803c020b3aee66cd8887123234ea0c6e7143c0add73ff431ed"], doc["inputs"]["rel"][0])
        self.assertEqual(["a.txt", "100644", "78981922613b2afb6025042ff6bd878ac1994e85"], doc["src"][0])
        self.assertEqual('{"a":["ä"],"b":1}'.encode(), formats.canonical({"b": 1, "a": ["ä"]}))

    def test_differences(self):
        old = json.loads(self.key())
        self.write("a.txt", "b\n")
        self.fill("two")
        new = json.loads(self.key(dep="1" * 64, some="y"))
        lines = keys.differences(old, new)
        self.assertEqual(["file a.txt: changed", "rel: f: changed", "output of d: 000000000000 -> 111111111111",
                          "environment SOME: 'x' -> 'y'"], lines)

    def test_a_folder_that_changes_while_it_is_read(self):
        folder = keys.Folder("rel", f"{self.home}/rel")
        time.sleep(0.01)
        self.fill("three")
        with self.assertRaisesRegex(PipeError, "changed while it was read"):
            folder.hash(["f"])


if __name__ == "__main__":
    unittest.main()

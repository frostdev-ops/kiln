# SPDX-License-Identifier: MIT
"""The language of `expect`: what it can say, what it refuses, and that a value nobody saw is neither true nor false."""
import unittest

import world  # noqa: F401  (puts tools/pipe on the path)
from lab import expect, judge
from lab.expect import Unseen, Wrong


class Scope:
    def __init__(self, names=None):
        self.names = names or {}

    def call(self, name, args):
        if name == "blind":
            return Unseen("nobody looked")
        return judge.FUNCTIONS[name](None, *args)


def said(text, **names):
    return expect.judge(expect.parse(text), Scope(names))


class Says(unittest.TestCase):
    def test_values(self):
        for text, names in (("2 + 3 * 4 == 14", {}), ("(2 + 3) * 4 == 20", {}), ("-2 < -1", {}), ("7 / 2 == 3.5", {}), ("1 < 2 < 3", {}),
                            ("x.a.b == 5", {"x": {"a": {"b": 5}}}), ("x[1] == 'b'", {"x": ["a", "b"]}), ("x[-1] == 'b'", {"x": ["a", "b"]}), ('"a" in ["a", "b"]', {}),
                            ('"c" not in ["a", "b"]', {}), ("not false and true", {}), ("x != none", {"x": 3}), ("len(x) == 2", {"x": [1, 2]}),
                            ("max(1, 5, 3) == 5 and min([4, 2]) == 2", {}), ("abs(0 - 3) == 3", {}), ('"b" in "abc"', {})):
            with self.subTest(text):
                self.assertIs(said(text, **names)[0], True)
        self.assertIs(said("3 < 2 < 5")[0], False)

    def test_a_miss_shows_the_values(self):
        ok, found = said("a.given == a.left", a={"given": 3, "left": 1})
        self.assertIs(ok, False)
        self.assertIn("3", found)
        self.assertIn("1", found)

    def test_unseen_is_neither(self):
        for text in ("blind() == 3", "blind() + 1 > 2", "not (blind() == 3)", "blind() == 3 and true", "blind() == 3 or false", "x.b == 1", "x.b != 1", "l[5] == 1", "1 / (x.a - 1) == 1"):
            with self.subTest(text):
                ok, found = said(text, x={"a": 1}, l=[1])
                self.assertIsInstance(ok, Unseen)
                self.assertTrue(found)
        self.assertIs(said("blind() == 3 and false")[0], False)
        self.assertIs(said("blind() == 3 or true")[0], True)

    def test_refused_when_read(self):
        for text, why in (("", "empty"), ("a = 3", "=="), ("a == ", "end"), ("(1 + 2", ")"), ("1 2", "left over"), ('"open', "no end"), ("a & b", "and"),
                          ("a; b", "means nothing"), ("lambda: 1", ""), ("a if b else c", ""), ("x[", ""), ("a.b()", ""), ("a not b", ""), ("`ls`", "")):
            with self.subTest(text):
                with self.assertRaises(Wrong) as e:
                    expect.parse(text)
                self.assertIn(why, str(e.exception))
        for text in ("(" * 100 + "1" + ")" * 100, "1+" * 300 + "1", "[" * 100 + "]" * 100, "-" * 100 + "1", "1 == " + "x" * 700):
            with self.assertRaises(Wrong):
                expect.parse(text)

    def test_a_field_is_an_entry_and_never_a_part_of_python(self):
        self.assertIsInstance(said("a.__class__ == 1", a={"x": 1})[0], Unseen)
        for thing in (3, "x", [1]):
            with self.assertRaises(Wrong):
                said("a.__class__ == 1", a=thing)

    def test_mistakes_seen_before_a_run(self):
        functions = {n: judge.arity(f) for n, f in judge.FUNCTIONS.items()}

        def wrong(text):
            return "; ".join(w for _, w in expect.problems(expect.parse(text), {"dummy"}, functions))
        self.assertEqual(wrong("hits(dummy) == 3"), "")
        self.assertIn("dummy", wrong("hits(dumy) == 3"))
        self.assertIn("hits", wrong("hit(dummy) == 3"))
        self.assertIn("hits", wrong("hits() == 3"))
        self.assertIn("hits", wrong("hits(dummy, dummy, dummy) == 3"))

    def test_wrong_while_judged(self):
        for text, names in (("a + 1 == 2", {"a": "x"}), ("a < 1", {"a": "x"}), ("1 not in a", {"a": 3}), ("a.b == 1", {"a": 3}), ("a and true", {"a": 3}), ("a", {"a": 3})):
            with self.subTest(text):
                with self.assertRaises(Wrong):
                    said(text, **names)


class Verdicts(unittest.TestCase):
    """Every way a run can end, and what it means."""
    good, bad, blind = (dict(id=i, expect="", ok=ok, found="f") for i, ok in (("good", True), ("bad", False), ("blind", None)))

    def says(self, *args, **kw):
        return judge.decide(*args, **kw)[0]

    def test_all(self):
        good, bad, blind = self.good, self.bad, self.blind
        for want, got in (
                ("PASS", self.says("done", "", [good], [good])), ("FAIL", self.says("done", "", [good, bad], [good])),
                ("FAIL", self.says("done", "", [blind, bad], [])), ("UNSURE", self.says("done", "", [good, blind], [good])),
                ("UNSURE", self.says("done", "", [bad], [bad])), ("UNSURE", self.says("done", "", [good], [blind])),
                ("UNSURE", self.says("early", "no dog", [good], [good])), ("UNSURE", self.says("early", "no dog", [bad], [good])),
                ("UNSURE", self.says("done", "", [good], [], clean=False)), ("FAIL", self.says("done", "", [bad], [], clean=False)),
                ("UNSURE", self.says("done", "", [good], [], steady=40.0, needs_steady=True)), ("UNSURE", self.says("done", "", [bad], [], needs_steady=True)),
                ("PASS", self.says("done", "", [good], [], steady=59.0, needs_steady=True)), ("PASS", self.says("done", "", [good], [], steady=40.0)),
                ("STOPPED", self.says("stopped", "x", [bad], [])), ("BROKEN", self.says("broken", "x", [bad], [])), ("INFRA", self.says("machine", "x", [bad], [])),
                ("UNSURE", self.says("gone", "x", [bad], [])), ("FAIL", self.says("gone", "x", [good], [], reference="up")),
                ("UNSURE", self.says("gone", "x", [bad], [], reference="old")), ("INFRA", self.says("gone", "x", [bad], [], reference="bare"))):
            self.assertEqual(want, got)

    def test_second_tries(self):
        def r(v, m=""):
            return dict(verdict=v, exit=0, began="b", wall_s=1.0, message=m, evidence="e")
        for first, second, want in (("FAIL", "FAIL", "FAIL"), ("FAIL", "PASS", "UNSURE"), ("FAIL", "INFRA", "UNSURE"), ("FAIL", "BROKEN", "BROKEN"),
                                    ("FAIL", "STOPPED", "STOPPED"), ("INFRA", "PASS", "PASS"), ("INFRA", "FAIL", "FAIL")):
            out = judge.combine([r(first, "one"), r(second, "two")])
            self.assertEqual((want, [t["verdict"] for t in out["tries"]]), (out["verdict"], [first]), (first, second))
        self.assertIn("one", judge.combine([r("FAIL", "one"), r("PASS", "two")])["message"])
        self.assertEqual(judge.combine([r("PASS")])["tries"], [])
        self.assertEqual([judge.again(v) for v in ("PASS", "FAIL", "UNSURE", "INFRA", "BROKEN", "STOPPED")], [None, "alone", None, "elsewhere", None, None])


if __name__ == "__main__":
    unittest.main()

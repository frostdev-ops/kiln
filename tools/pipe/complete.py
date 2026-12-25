# SPDX-License-Identifier: MIT
"""Finds forgotten checks: a file that looks like a test, or a tool with --check, that no entry of pipeline/checks runs.

complete.py FOLDER     exit 0: every one belongs to an entry or stands in not-a-check.toml with a reason; 1: the findings

A file belongs to an entry when the entry discovers it, names it in `run` or `covers`, or when a script that belongs to
one names it: by its path, by its file name if the file lies beside or below the script, or by a file name that is there only once.
A comment names nothing. A file with a reason is not taken by its name alone: a script may name it in a message.
"""
import json
import os
import re
import shlex
import sys
import tomllib

sys.path.insert(0, os.path.dirname(os.path.realpath(__file__)))
import graph  # noqa: E402
from formats import STEPS_SCHEMA, PipeError  # noqa: E402

NOT = graph.NOT_ENTRIES[0]
VENDORED = re.compile(r"(^|/)(third_party|node_modules|upstream)/")
TEST = re.compile(r"""(^|/)(
    test_[^/]*\.(py|mjs|sh) | [^/]*_test\.(py|mjs|sh) | test-[^/]*\.(sh|mjs) | (self)?test\.(sh|py) |
    tests?/(.*/)?run[^/]*\.(sh|py) | [^/]*\.(test|spec|it)\.(ts|tsx|js|mjs) |
    [^/]*Tests\.csproj | managed/tests/[^/]+/[^/]+\.csproj | schema/tests/[^/]+\.mjs | (crates|runner|gpl|launcher/src-tauri)/(.*/)?tests/[^/]+\.rs )$""", re.X)
SCRIPT = re.compile(r"\.(py|sh|ts|mjs|js)$")
# the option where a tool takes it, not where another tool is called with it
CHECKS = re.compile(r"""add_argument\([^)\n]*["']--check["'] | ["']--check["']\ (not\ )?in\  | (==|===)\ *["']?--check\b |
                        ^\s*--check(\||\)) | includes\(["']--check["']\) | \ in\ [({\[][^)}\]\n]*["']--check["']""", re.X | re.M)
WORD = re.compile(r"[A-Za-z0-9_./-]+\.(?:py|sh|mjs|ts|js)\b")
COMMENT = re.compile(r'\A(?:\s|#[^\n]*\n)*r?"""[\s\S]*?"""|^[ \t]*(?:#|//)[^\n]*', re.M)  # a file's docstring, and whole lines
MUST = ("tier", "class", "owner", "protects")


def looks(path, text):
    """Why a file belongs in the catalogue, or None."""
    if VENDORED.search(path):
        return None
    if TEST.search(path):
        return "looks like a test"
    if SCRIPT.search(path) and not path.startswith("tools/pipe/") and "--check" in text(path) and CHECKS.search(text(path)):
        return "is a tool with --check"
    return None


class Repo:
    def __init__(self, folder):
        self.folder = folder
        found = []
        for base, dirs, files in os.walk(folder):
            dirs[:] = [d for d in dirs if d != ".git"]
            found += [os.path.relpath(os.path.join(base, f), folder) for f in files]
        self.files = graph.Files(found)
        self.texts = {}

    def text(self, path):
        if path not in self.texts:
            with open(f"{self.folder}/{path}", encoding="utf-8", errors="replace") as f:
                self.texts[path] = f.read()
        return self.texts[path]


def owned(repo, declared, wanted, excused):
    """{path: entry} for the wanted files that belong to one, and what the entries get wrong."""
    out, bad, todo = {}, [], []
    names = {}
    for p in wanted:
        names.setdefault(p.rpartition("/")[2], []).append(p)

    def take(path, entry):
        if path not in out:
            out[path] = entry
            todo.append(path)

    for name, (where, e) in declared.entries.items():
        if e["kind"] not in ("check", "lab"):
            continue
        if where != graph.STEPS_FILE:
            lacks = [k for k in MUST if k not in e]
            if lacks:
                bad.append((where, f"[check.{name}] does not say its {', '.join(lacks)}"))
        found, taken = set(), set()
        for p in e.get("discover", []):
            if ":" not in p:
                (taken if p.startswith("!") else found).update(repo.files.match(p.removeprefix("!")))
        words = shlex.split(e["run"])
        for p in found - taken | {w for w in words if w in repo.files.known}:
            take(p, name)
        for p in e.get("covers", []):
            rule = re.sub(r"\{[^{}]*\}", "**" if p.startswith("{") else "*", p)
            hits = repo.files.match(rule)
            if not hits:
                bad.append((where, f"[check.{name}] covers {p!r}, and no such file is there"))
            for h in hits:
                take(h, name)
    while todo:
        path = todo.pop()
        if not SCRIPT.search(path):
            continue
        here = path.rpartition("/")[0]
        for word in set(WORD.findall(COMMENT.sub("", repo.text(path)))):
            base = word.rpartition("/")[2]
            for p in names.get(base, ()):
                if p != path and p not in excused and (word.endswith(p) or p.startswith(here + "/") or len(names[base]) == 1):
                    take(p, out[path])
    return out, bad


def reasons(repo):
    """The patterns of not-a-check.toml. A reason is a sentence, not a word."""
    if NOT not in repo.files.known:
        return {}, []
    doc = tomllib.loads(repo.text(NOT))
    if doc.get("schema") != STEPS_SCHEMA or set(doc) - {"schema", "files"}:
        return {}, [(NOT, f"must hold schema = {STEPS_SCHEMA} and [files], nothing else")]
    files = doc.get("files", {})
    return files, [(NOT, f"{p!r} needs a reason that somebody else understands") for p, why in files.items()
                   if not isinstance(why, str) or len(why.split()) < 3]


def findings(folder):
    repo = Repo(folder)
    declared = graph.parse({p: repo.text(p) for p in repo.files.paths
                            if p == graph.STEPS_FILE or (graph.CHECKS.fullmatch(p) and p not in graph.NOT_ENTRIES)})
    wanted = {p: why for p in repo.files.paths for why in [looks(p, repo.text)] if why}
    allowed, wrong = reasons(repo)
    named = {pattern: [p for p in repo.files.match(pattern) if p in wanted] for pattern in allowed}
    mine, bad = owned(repo, declared, wanted, {p for hits in named.values() for p in hits})
    bad += wrong
    excused = set()
    for pattern, hits in named.items():
        if not hits:
            bad.append((NOT, f"{pattern!r} matches no file that looks like a check any more: remove the line"))
        elif all(p in mine for p in hits):
            bad.append((NOT, f"{pattern!r} belongs to {mine[hits[0]]}, which runs it: remove the line"))
        excused.update(hits)
    bad += [(p, f"{why} and no entry runs it: add it to an entry of pipeline/checks (discover or covers), or to {NOT} with the reason")
            for p, why in wanted.items() if p not in mine and p not in excused]
    return bad, len(wanted), len(excused - set(mine))


def main(argv):
    if len(argv) != 2:
        print("usage: complete.py FOLDER", file=sys.stderr)
        return 2
    try:
        bad, wanted, excused = findings(argv[1])
    except (PipeError, tomllib.TOMLDecodeError) as e:
        bad, wanted, excused = [("pipeline", str(e))], 0, 0
    for path, text in bad:
        print(f"{path}: {text}")
    print(f"{wanted} files look like a check; {wanted - excused - sum(p != NOT and 'no entry runs' in t for p, t in bad)} belong to an entry, "
          f"{excused} have a reason not to; {len(bad)} findings")
    if os.environ.get("PIPE_REPORT"):
        with open(os.environ["PIPE_REPORT"], "w", encoding="utf-8") as f:
            json.dump({"findings": [{"file": p, "message": t} for p, t in bad[:200]]}, f)
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))

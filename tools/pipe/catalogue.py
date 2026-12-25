# SPDX-License-Identifier: MIT
"""`pipe check` and `pipe fix`: which checks a command means, what a change touches, and generated files put back into the working tree."""
import dataclasses
import fnmatch
import os
import re
import subprocess
import tomllib

import graph as graphs
from formats import PipeError, write_atomic

# what a tier runs: a later one holds the earlier ones, `release` needs a finished folder and stands alone
TIERS = {"edit": ("edit",), "merge": ("edit", "merge"), "full": ("edit", "merge", "full"),
         "nightly": ("edit", "merge", "full", "nightly"), "release": ("release",)}


@dataclasses.dataclass
class Asked:
    target: str      # check:full, check:changed, check:api-record …
    why: str
    names: list      # entries or steps
    because: dict    # step -> what touches it (only for check:changed)
    later: dict      # the same for touched steps of the nightly tier: named, not run


def entries(graph):
    """{entry: its table} of every check, also of those whose input folder was not given."""
    return {n: e for n, (_, e) in graph.tables.items() if e["kind"] == "check"}


def asked(graph, tree, ids, tier=None, base=None):
    """What `pipe check` was asked for."""
    if ids:
        names = [n for x in ids for n in named(graph, x)]
        return Asked("check:" + "+".join(ids), "the checks named in the command", list(dict.fromkeys(names)), {}, {})
    if tier:
        names = [n for n, e in entries(graph).items() if e.get("tier") in TIERS[tier]]
        if not names:
            raise PipeError(f"no check has the tier {' or '.join(TIERS[tier])}: a run of nothing would look like a pass")
        return Asked(f"check:{tier}", f"every check of the tier {tier}", names, {}, {})
    commit, paths = changed(tree, base)
    because, later = {}, {}
    if paths:
        checks = entries(graph)
        for step, reason in touched(graph, paths, tree.files, tables_at(tree, commit, graph)).items():
            t = checks.get(graph.steps[step].entry, {}).get("tier")
            if t in TIERS["full"]:
                because[step] = reason
            elif t == "nightly":
                later[step] = reason
    return Asked("check:changed", f"what the {len(paths)} files changed since {commit[:9]} touch", list(because), because, later)


def again(graph, tree, target):
    """What another machine was asked for, from the target of its run."""
    words = target.removeprefix("check:")
    if words == "changed":
        raise PipeError("check:changed depends on what one machine compares with: name the checks, or a tier")
    return asked(graph, tree, [], words) if words in TIERS else asked(graph, tree, words.split("+"))


def named(graph, text):
    """An entry, a step, or a pattern of them: api-*"""
    checks = entries(graph)
    known = [*checks, *(s for n in checks for s in graph.entries.get(n, ()) if s != n)]
    hits = [text] if text in known else []
    if not hits and re.search(r"[*?\[]", text):
        hits = [n for n in checks if fnmatch.fnmatchcase(n, text)] or [n for n in known if fnmatch.fnmatchcase(n, text)]
    if not hits:
        raise PipeError(f"no check is called {text!r}.{graphs._near(text, known)} pipe check --plan lists them all")
    return hits


# ---------------------------------------------------------------- what a change touches

def changed(tree, base=None):
    """(commit, paths): everything that differs from where this branch left the main line, uncommitted and new files too."""
    for ref in [base] if base else ["origin/main", "main"]:
        if _git(tree, "rev-parse", "--verify", "-q", f"{ref}^{{commit}}"):
            commit = _git(tree, "merge-base", ref, "HEAD")
            if not commit:
                raise PipeError(f"{ref} and this branch have no commit in common (a clone without its history?): "
                                f"name the commit to compare with: --base COMMIT")
            out = tree.git("diff-tree", "-r", "-z", "--no-renames", "--name-only", commit, tree.tree)
            return commit, [p for p in out.split("\0") if p]
    raise PipeError((f"there is no commit {base!r}" if base else "there is neither origin/main nor main to compare with") +
                    ": name one with --base COMMIT, or run everything with --full")


def _git(tree, *args):
    r = subprocess.run(["git", "-C", tree.repo, *args], capture_output=True, text=True, env=tree.env)
    return r.stdout.strip() if r.returncode == 0 else ""


def tables_at(tree, commit, graph):
    """{entry: its table} as the step files had them at that commit."""
    out = {}
    for path in sorted({where for where, _ in graph.tables.values()}):
        try:
            doc = tomllib.loads(_git(tree, "show", f"{commit}:{path}"))
        except tomllib.TOMLDecodeError:
            continue  # it was no step file then: all of it is new
        for table in ("step", "check"):
            for name, e in doc.get(table, {}).items():
                out[name] = {**({"kind": "check"} if table == "check" else {}), **e}
    return out


def touched(graph, paths, files, before):
    """{step: why} for every step that reads one of these paths, came with this change, or depends on such a step.
    files: the repository's paths now; before: the entries' tables then."""
    paths, direct = set(paths), {}
    gone = sorted(p for p in paths if p not in files)
    for name, (_, table) in graph.tables.items():
        reason = ""
        old = before.get(name)
        if old is None:
            reason = "a new entry"
        elif _norm(old) != _norm(table):
            reason = "its entry changed"
        elif gone:
            rules = [_loose(p) for p in table.get("src", []) if ":" not in p and not p.startswith("!")]
            hit = next((p for p in gone if any(r.fullmatch(p) for r in rules)), None)
            reason = f"{hit} is gone" if hit else ""
        for s in graph.entries.get(name, ()):
            hit = reason or next((p for p in graph.steps[s].src if p in paths), "")
            if hit:
                direct[s] = hit
    found = {}
    for s in graph.ordered(graph.steps):
        why = direct.get(s.name) or next((f"{d}: {found[d]}" for d in s.deps if d in found), "")
        if why:
            found[s.name] = why
    return found


def _norm(table):
    return {k: [v] if k == "discover" and isinstance(v, str) else v for k, v in table.items()}


def _loose(text):
    """A src pattern whose {name}, {path} and {dir} stand for anything."""
    return re.compile(".*".join(graphs.pattern(x).pattern if x else "" for x in re.split(r"\{[^{}]*\}", text)))


# ---------------------------------------------------------------- pipe fix

def fixers(graph, ids):
    """For every named check with `fix`: a step that makes its generated files. It is a build step, so nothing of it runs in the
    working tree: put_back copies what it made."""
    out = {}
    can = sorted(n for n, e in entries(graph).items() if "fix" in e)
    for x in ids:
        for n in named(graph, x):
            for name in graph.entries.get(n, [n]):
                s = graph.steps.get(name)
                if s is None or not s.fix:
                    raise PipeError(f"{name} has no generated files that pipe could make: mend what it names by hand. "
                                    f"pipe fix can do: {', '.join(can) or 'nothing yet'}")
                out[f"{name}.fix"] = dataclasses.replace(
                    s, name=f"{name}.fix", kind="build", run=s.fix, src=tuple(sorted({*s.src, s.fix[0]})), out=s.fixes,
                    limit_s=max(s.limit_s, 600), why=f"the generated files of {name}")
    return out


def put_back(tree, store, step, outputs, patch=None):
    """Copies the files a fixer made into the working tree, and removes generated ones it no longer makes. -> [(what, path)]
    With `patch` the working tree stays as it is and a patch for `git apply` is written there."""
    rules = [graphs.pattern(p) for p in step.out]
    made = {o["path"]: o for o in outputs}
    stale = [p for p in tree.files if p not in made and any(r.fullmatch(p) for r in rules)]
    todo = []
    for path, o in made.items():
        data = store.read(o["sha256"])
        if data is None:
            raise PipeError(f"{path} is gone from the store or damaged: start the same command again", "INFRA")
        if path not in tree.files or tree.read(path) != data:
            todo.append((path, o, data))
    if patch is None:
        for path, o, data in todo:
            full = f"{tree.repo}/{path}"
            if os.path.islink(full) or os.path.isdir(full):
                raise PipeError(f"{full} is a link or a folder, not the generated file it should be: look at it, then remove it")
            os.makedirs(os.path.dirname(full), exist_ok=True)
            write_atomic(full, data, 0o755 if tree.files.get(path, (o["mode"],))[0].endswith("755") else 0o644)
        for path in stale:
            os.unlink(f"{tree.repo}/{path}")
    else:
        tree.git("read-tree", tree.tree)
        for path, o, data in todo:
            blob = tree.git("hash-object", "-w", "--stdin", data=data).strip()
            mode = tree.files[path][0] if path in tree.files else "100" + o["mode"]
            tree.git("update-index", "--add", "--cacheinfo", f"{mode},{blob},{path}")
        for path in stale:
            tree.git("update-index", "--force-remove", "--", path)
        after = tree.git("write-tree").strip()
        write_atomic(patch, tree.git("diff-tree", "-p", "--binary", "--no-renames", tree.tree, after, raw=True))
    return [("new" if p not in tree.files else "changed", p) for p, _, _ in todo] + [("removed", p) for p in stale]

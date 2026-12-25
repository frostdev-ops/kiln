# SPDX-License-Identifier: MIT
"""pipe lab ...: the command. An option it does not know ends it (exit 4), so that nobody believes it was heard."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import traceback

import formats
import keys

from . import expect, judge, parts as part_store, run as runner, scenario as scenarios, verbs
from .mods import BuildFailed, Mods
from .play import Broken, Machine, Stopped

HOW = """
check, run and list take scenario ids; without one, all of labs/. --labs DIR looks in other folders too (scenarios that are not public).
Folders: PIPE_STORE (~/kiln-store) holds the parts, PIPE_RUNS (~/kiln-runs) the runs.
"""


class Parser(argparse.ArgumentParser):
    def error(self, message):
        raise Broken(f"{message}\n{self.format_usage().strip()}")


def parser():
    p = Parser(prog="pipe lab", description="Server labs: a scenario on a real server, judged by facts.", epilog=HOW, allow_abbrev=False,
               formatter_class=argparse.RawDescriptionHelpFormatter)
    subs = p.add_subparsers(dest="what", required=True, parser_class=Parser)

    def sub(name, text):
        q = subs.add_parser(name, help=text, description=text, allow_abbrev=False)
        q.add_argument("--labs", action="append", default=[], metavar="DIR", help="another folder of scenarios")
        return q
    def machine(q):
        for kind in ("game", "wine", "prefix"):
            q.add_argument(f"--{kind}", metavar="KEY", help=f"which {kind} part")
        q.add_argument("--game-from", metavar="DIR", help="a folder with the dedicated server, to take the game from when this machine has no part of it (or KILN_LAB_GAME)")
    q = sub("check", "what is wrong with scenarios, before any machine is used")
    q.add_argument("id", nargs="*")
    q.add_argument("--compile", action="store_true", help="build their lab mods too")
    q.add_argument("--json", action="store_true")
    q = sub("list", "the scenarios")
    q.add_argument("--gate", action="store_true", help="only the release gate set")
    q = sub("run", "runs scenarios, each on a server of its own")
    q.add_argument("id", nargs="*")
    q.add_argument("--gate", action="store_true", help="the release gate set")
    q.add_argument("--once", action="store_true", help="no second try after a red (whoever calls this does it)")
    q.add_argument("--side", type=int, metavar="N", help="at most N servers at a time")
    q.add_argument("--keep-lab", action="store_true", help="the server's folder stays")
    q.add_argument("--runtime", metavar="KEY|DIR", help="Kiln as it is installed: a part, or a folder that becomes one")
    q.add_argument("--tools", metavar="KEY|DIR", help="what no release has (kiln/services/kiln-labbot.dll): a part, or a folder that becomes one")
    q.add_argument("--last", metavar="KEY|DIR", help="the last released Kiln as it is installed: a red is played again on it, and says whose fault it is")
    q.add_argument("--last-tools", metavar="KEY|DIR", help="as --tools, of the last release's build")
    q.add_argument("--also", action="append", default=[], metavar="NAME=DIR", help="files for the server's folder that a scenario asks for ([server] also)")
    machine(q)
    q = sub("ready", "brings what every lab needs on this machine, the game, Wine and a prefix, when it is not there")
    machine(q)
    q = sub("judge", "judges the evidence of a run again, without a server")
    q.add_argument("dir")
    q.add_argument("--with", dest="use", metavar="DIR", help="another version of the scenario's folder")
    q = sub("part", "the parts on this machine")
    q.add_argument("op", choices=["list", "add", "check", "drop"])
    q.add_argument("args", nargs="*", metavar="KIND/KEY [FOLDER]")
    q.add_argument("--fact", action="append", default=[], metavar="NAME=VALUE", help="for add: what is known about it (stamp=…, exe_sha256=…, for a prefix wine=…)")
    sub("words", "every verb, function and event a scenario can use")
    return p


class StepFiles:
    """The files of a step of the engine: its folder is no checkout, and the engine itself notes the commit. As keys.Tree: path -> (mode, blob id)."""
    commit, tree, dirty = "", "", False

    def __init__(self, folder):
        self.files = {}
        for home, _, names in os.walk(folder):
            for n in names:
                p = Path(home, n)
                data = os.readlink(p).encode() if p.is_symlink() else p.read_bytes()
                mode = "120000" if p.is_symlink() else "100755" if os.access(p, os.X_OK) else "100644"
                self.files[p.relative_to(folder).as_posix()] = (mode, hashlib.sha1(b"blob %d\0" % len(data) + data).hexdigest())


def tree_of(repo, scratch):
    return keys.Tree.of(str(repo), scratch) if (repo / ".git").exists() else StepFiles(repo)


def repo_of(start="."):
    """The checkout around this folder, or the folder of the engine's step that runs here."""
    step = os.environ.get("PIPE_SRC")
    if step and Path(start).resolve().is_relative_to(Path(step).resolve()):
        return Path(step).resolve()
    r = subprocess.run(["git", "-C", start, "rev-parse", "--show-toplevel"], capture_output=True, text=True)
    if r.returncode:
        raise Broken(f"{Path(start).resolve()} is in no git checkout: start this inside the repository")
    return Path(r.stdout.strip())


def store():
    """The store whose part/ holds the parts. In a lab step of the engine PIPE_PARTS names that folder."""
    if parts := os.environ.get("PIPE_PARTS"):
        if Path(parts).name != "part":
            raise Broken(f"PIPE_PARTS={parts}: it is the folder `part` of a store")
        return str(Path(parts).parent)
    return os.environ.get("PIPE_STORE") or "~/kiln-store"


def runs():
    """In a step of the engine its own TMPDIR, which goes with the step; the evidence is copied to its outputs (`hand_over`)."""
    if os.environ.get("PIPE_PARTS"):
        return os.environ["TMPDIR"] + "/labs"
    return os.environ.get("PIPE_RUNS") or "~/kiln-runs"


def hand_over(home):
    """The evidence of a run as outputs of the engine's step (out = ["lab/**"]). Returns where it lies for whoever reads the result."""
    if not os.environ.get("PIPE_PARTS"):
        return str(home)
    shutil.copytree(home, Path(os.environ["PIPE_OUT"]) / "lab", ignore=shutil.ignore_patterns(".held"), dirs_exist_ok=True)
    return "the step's outputs: lab/"


def say(text):
    print(text, file=sys.stderr, flush=True)


def find(repo, a):
    """The scenarios asked for: (their folders, Known)."""
    homes = [repo / "labs", *(Path(x).resolve() for x in a.labs)]
    for h in homes[1:]:
        if not h.is_dir():
            raise Broken(f"--labs {h}: there is no such folder")
    have = {}
    for f in scenarios.folders(homes):
        if f.name in have:
            raise Broken(f"two scenarios are called {f.name!r}: {have[f.name]} and {f}")
        have[f.name] = f
    wanted = getattr(a, "id", None) or list(have)
    for x in wanted:
        if x not in have:
            raise Broken(f"there is no scenario {x!r}" + expect.like(x, have))
    if not wanted:
        raise Broken(f"there is no scenario in {', '.join(map(str, homes))}")
    return [have[x] for x in dict.fromkeys(wanted)], scenarios.Known(repo, homes)


def checked(folders, repo, known):
    """[(scenario or None, problems)]"""
    return [scenarios.load(f, repo, known) for f in folders]


def bad(problems):
    return [p for p in problems if p.level == "wrong"]


def check(repo, a):
    folders, known = find(repo, a)
    found = checked(folders, repo, known)
    problems = [p for _, ps in found for p in ps]
    if a.compile and not bad(problems):
        with tempfile.TemporaryDirectory(prefix="lab-tree-") as scratch:
            wanted = {}
            for s, _ in found:
                for m in s.mods:
                    if wanted.setdefault(m, known.mod(m, s)) != known.mod(m, s):
                        raise Broken(f"two scenarios have different mods called {m!r}: check them one after the other")
            try:
                Mods(repo, part_store.Parts(store(), say), tree_of(repo, scratch).files, say).get(wanted)
            except BuildFailed as exc:
                problems += [scenarios.Problem(f, n, m) for f, n, m in exc.found] or [scenarios.Problem("labs", 1, str(exc))]
    if a.json:
        print(json.dumps(dict(schema=1, scenarios=[f.name for f in folders], problems=[vars(p) for p in problems]), ensure_ascii=False, indent=1))
    else:
        for p in problems:
            print(p)
        n = len(bad(problems))
        print(f"{'BROKEN' if n else 'PASS'}: {len(folders)} scenarios, {n} mistakes, {len(problems) - n} notes")
    return formats.EXIT["BROKEN" if bad(problems) else "PASS"]


def fresh(folder):
    """Raises when a folder is no Kiln as it is installed, or not only that: what a server wrote there would be in every lab."""
    folder = Path(folder)
    if not (folder / "kiln").is_dir() or not (folder / "dinput8.dll").is_file():
        raise Broken(f"{folder}: an installed Kiln has the folder kiln and the file dinput8.dll")
    if used := next((x for x in ("kiln/logs", "kiln/state", "kiln/data", "kiln/crash-reports", "savegame", "logs", "enshrouded_server.exe") if (folder / x).exists()), None):
        raise Broken(f"{folder} holds {used}: a server ran there, or it is the game's own folder. Unpack Kiln into an empty folder and name that")


def folder_part(setup, kind, text, how, option=""):
    """--runtime, --tools, --last and --last-tools: the key of a part, or a folder, which becomes a part under the hash of its files."""
    if text and (os.sep in text or Path(text).is_dir()):
        if kind == "runtime":
            fresh(text)
        elif not Path(text).is_dir():
            raise Broken(f"--{option.replace('/', '-')}{kind} {text}: there is no such folder")
        text = setup.parts.add(kind, part_store.digest_of(setup.parts.table(Path(text)))[:24], text).key
    return setup.choose(kind, text, how, option)


def run(repo, a):
    folders, known = find(repo, a)
    found = checked(folders, repo, known)
    wrong = [p for _, ps in found for p in bad(ps)]
    if wrong:  # nothing is started for a scenario that cannot work
        for p in wrong:
            print(p)
        print(f"BROKEN: {len(wrong)} mistakes; no server was started")
        return report("BROKEN", f"{wrong[0]}" + (f"; {len(wrong) - 1} more" if len(wrong) > 1 else ""),
                      findings=[dict(file=p.file, line=p.line, message=p.text) for p in wrong])
    chosen = [s for s, _ in found if s.gate or not a.gate]
    if not chosen:
        raise Broken("no scenario has gate = true")
    engine = bool(os.environ.get("PIPE_REPORT"))
    with tempfile.TemporaryDirectory(prefix="lab-tree-") as scratch:
        setup = runner.Setup(repo, tree_of(repo, scratch), store(), runs(), say, keep_lab=a.keep_lab)
        if a.side:
            setup.room.slots = min(max(1, a.side), setup.room.slots)
        heed_signals(setup)
        setup.choose_machine(a.game, a.wine, a.prefix, a.game_from)
        if a.tools:
            folder_part(setup, "tools", a.tools, "It comes from the build of Kiln, beside the release.")
        folder_part(setup, "runtime", a.runtime, "Make it with the build, or name an installed Kiln with --runtime FOLDER.")
        if a.last:
            folder_part(setup, "runtime", a.last, "It is the last release's server pack, unpacked.", "last/")
            if a.last_tools:
                folder_part(setup, "tools", a.last_tools, "It is built from the last release's commit.", "last/")
        elif a.last_tools:
            raise Broken("--last-tools goes with --last")
        for x in a.also:
            name, _, folder = x.partition("=")
            if not Path(folder or "/nonexistent").is_dir():
                raise Broken(f"--also {x}: NAME=FOLDER, and the folder is there")
            setup.also[name] = setup.files_of(Path(folder), name)
        home, results = runner.run_all(chosen, setup, known, once=a.once or engine)
        where = hand_over(home)
    worst = formats.worst(r["verdict"] for r in results)
    print("\n".join(runner.told(s, r) for s, r in zip(chosen, results)))
    print(f"{worst}: {len(results)} scenario{'s' * (len(results) != 1)}, evidence in {where}")
    first = next(r for r in results if r["verdict"] == worst)
    one = first if len(results) == 1 else {}
    return report(worst, first["message"], findings=[f for r in results for f in r["findings"]], evidence=where,
                  tests=dict(run=len(results), skipped=0, why={}), **{k: one[k] for k in ("facts", "controls", "parts", "health") if k in one})


def heed_signals(setup):
    for s in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP):
        signal.signal(s, lambda *_: setup.stop.set())


def ready(repo, a):
    began = time.monotonic()
    setup = runner.Setup(repo, None, store(), runs(), say)
    heed_signals(setup)
    setup.choose_machine(a.game, a.wine, a.prefix, a.game_from)
    print(f"ready after {time.monotonic() - began:.1f} s: {', '.join(p.name for p in setup.chosen.values())}")
    return 0


def report(verdict, message, **fields):
    """Tells the engine that started this as one of its steps; gives back the exit code."""
    path = os.environ.get("PIPE_REPORT")
    if path and verdict != "STOPPED":  # the engine knows by itself that it stopped the step
        Path(path).write_text(json.dumps(dict(verdict=verdict, message=message, **fields), ensure_ascii=False), encoding="utf-8")
    return formats.EXIT[verdict]


def list_(repo, a):
    folders, known = find(repo, a)
    for f in folders:
        s = scenarios.Reader(f, repo).read()
        if s and (s.gate or not a.gate):
            print(f"{s.id:32} {'gate ' if s.gate else '     '} {s.about}")
    return 0


def judge_(repo, a):
    if not (Path(a.dir) / "record.json").is_file():
        raise Broken(f"{a.dir} holds no evidence of a run (record.json)")
    verdict, message, facts, controls = runner.again_from(a.dir, repo, a.use)
    for x in [*controls, *facts]:
        print(f"  {'yes' if x['ok'] else 'NO ' if x['ok'] is False else '?  '} {x['id']}: {x['found']}")
    print(f"{verdict}: {message}")
    return formats.EXIT[verdict]


def part(repo, a):
    have = part_store.Parts(store(), say)

    def named(n):
        if len(a.args) != n or a.args[0].count("/") != 1:
            raise Broken(f"pipe lab part {a.op} KIND/KEY" + (" FOLDER" if n == 2 else ""))
        return a.args[0].split("/")
    if a.op == "list":
        for p in have.all():
            print(f"{p.name:48} {p.manifest['size'] / 1e6:8.0f} MB  {len(p.manifest['files']):6} files  {p.digest[:16]}  "
                  + " ".join(f"{k}={str(v)[:24]}" for k, v in p.facts.items()))
        return 0
    if a.op == "add":
        kind, key = named(2)
        facts = dict(x.split("=", 1) for x in a.fact if "=" in x)
        if len(facts) != len(a.fact):
            raise Broken("--fact is NAME=VALUE")
        if kind == "runtime":
            fresh(a.args[1])
        exe = Path(a.args[1]) / "enshrouded_server.exe"
        if kind == "game" and "exe_sha256" not in facts and exe.is_file():
            facts["exe_sha256"] = part_store.file_hash(exe)
        print(have.add(kind, key, a.args[1], facts).name)
        return 0
    if a.op == "check" and not a.args:
        chosen = list(have.all())
    else:
        kind, key = named(1)
        chosen = [have.need(kind, key, "")]
    for p in chosen:
        if a.op == "drop":
            have.drop(p)
            print(f"dropped {p.name}")
        else:
            got = have.check(p, whole=True)
            print(f"whole   {p.name} ({got['files']} files)")
    return 0


def words(repo, a):
    print("Verbs (do = ...):")
    for v in verbs.VERBS.values():
        fields = ", ".join([*(["who"] if v.who else []), *v.must, *(f"[{k}]" for k in v.may)])
        print(f"  {v.name}: {fields or 'no fields'}{'  (needs lab-agent)' if v.agent else ''}\n      {v.about}")
    print("Functions (expect = ...):")
    for name, f in judge.FUNCTIONS.items():
        print(f"  {name}: {' '.join(f.__doc__.split())}")
    print("Events (labs/EVENTS.md):\n  " + ", ".join(scenarios.Known(repo, []).events))
    return 0


def main(argv):
    try:
        a = parser().parse_args(argv)
        repo = repo_of()
        return dict(check=check, run=run, list=list_, ready=ready, judge=judge_, part=part, words=words)[a.what](repo, a)
    except (Broken, expect.Wrong) as exc:
        verdict, text = "BROKEN", str(exc)
    except (Stopped, KeyboardInterrupt) as exc:
        verdict, text = "STOPPED", str(exc) or "stopped"
    except Machine as exc:
        verdict, text = "INFRA", str(exc)
    except formats.PipeError as exc:
        verdict, text = exc.verdict, str(exc)
    except Exception as exc:  # a file that cannot be read, or a fault of this program. Python would end with 1 here, and that means "Kiln is broken"
        traceback.print_exc()
        verdict, text = "INFRA", f"the lab runner itself failed: {type(exc).__name__}: {exc}"
    print(f"{verdict}: {text}", file=sys.stderr)
    return report(verdict, text)

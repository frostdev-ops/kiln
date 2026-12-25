# SPDX-License-Identifier: MIT
"""What a run observed, the functions of `expect`, and the verdict.

A Record is everything a run saw: events, kept values, logs. The facts are expressions about it and about nothing else, so a run's
evidence can be judged again without a server (`pipe lab judge DIR`).
"""
import inspect
import json
from pathlib import Path

from . import expect, seen
from .expect import Unseen, Wrong

RECORD_SCHEMA = 1
STEADY = 54.0  # server steps a second; below that a timing question has no answer
AGENT = "lab-agent"


class Record:
    """events: dicts as labs/EVENTS.md has them. kept: what `as` named. lives: player -> [{start, bot, entity}], one per time in the world."""

    def __init__(self, folder=None, agent=False):
        self.folder, self.agent = Path(folder) if folder else None, agent
        self.events, self.kept, self.lives, self.steps, self.pauses = [], {}, {}, [], []
        self.start, self.live, self.players = 0, None, []
        self.health, self.end = {}, dict(end="done", why="", clean=True)

    # ---- while it runs ----
    def begin_start(self, start, tail):
        self.start, self.live = start, tail

    def add(self, event):
        self.events.append(event)

    def alive(self, name, bot, entity):
        self.lives.setdefault(name, []).append(dict(start=self.start, bot=bot, entity=entity))

    # ---- what the facts read ----
    def starts(self, start=None):
        """The starts a function looks at: all of them, or the one named."""
        if start is None:
            return range(1, self.start + 1)
        if not isinstance(start, int) or isinstance(start, bool) or not 1 <= start <= max(self.start, 1):
            return []
        return [start]

    def file(self, start, name):
        return self.folder / f"boot-{start}" / name if self.folder else Path("/nonexistent")

    def log(self, start):
        """The text of kiln.log of one start, or None."""
        if start == self.start and self.live is not None:
            return self.live.text
        try:
            return self.file(start, "kiln.log").read_text(encoding="utf-8", errors="replace")
        except OSError:
            return None

    def json(self, start, name):
        try:
            return json.loads(self.file(start, name).read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return None

    def names(self):
        out = {p: dict(name=p, lives=self.lives.get(p, []), **(self.lives[p][-1] if self.lives.get(p) else {})) for p in self.players}
        return {**out, **self.kept}

    def scope(self, event=None, functions=None):
        return Scope(self, event, functions or FUNCTIONS)

    # ---- kept with the evidence ----
    def save(self, path):
        data = dict(schema=RECORD_SCHEMA, agent=self.agent, start=self.start, players=self.players, lives=self.lives, kept=self.kept,
                    steps=self.steps, pauses=self.pauses, health=self.health, end=self.end, events=self.events)
        Path(path).write_text(json.dumps(data, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")

    @classmethod
    def load(cls, folder):
        folder = Path(folder)
        data = json.loads((folder / "record.json").read_text(encoding="utf-8"))
        if data.get("schema") != RECORD_SCHEMA:
            raise ValueError(f"{folder}/record.json: format {data.get('schema')!r}, this lab knows {RECORD_SCHEMA}")
        out = cls(folder, data["agent"])
        for k in ("start", "players", "lives", "kept", "steps", "pauses", "health", "end", "events"):
            setattr(out, k, data[k])
        return out


class Scope:
    """What an expression sees: the names, and the functions with the record in front."""

    def __init__(self, record, event, functions):
        self.record, self.functions, self.notes = record, functions, []
        self.names = {**record.names(), **{k: v for k, v in (event or {}).items()}}

    def call(self, name, args):
        f = self.functions.get(name)
        if f is None:
            raise Wrong(f"there is no function {name}()" + expect.like(name, self.functions))
        if name != "seen":
            for a in args:
                if isinstance(a, Unseen):
                    return a
        got = f(self.record, *args)
        if isinstance(got, seen.Facts):
            self.notes.append(got.words())
            got = got.value()
        return got


# ---- the functions ------------------------------------------------------------------------------------------------------------

FUNCTIONS = {}


def function(f):
    """A function of `expect`. Its first parameter is the record; its docstring is its line in labs/README.md."""
    FUNCTIONS[f.__name__.rstrip("_")] = f
    return f


def arity(f):
    """(fewest, most) arguments, without the record."""
    ps = list(inspect.signature(f).parameters.values())[1:]
    most = 99 if any(p.kind is p.VAR_POSITIONAL for p in ps) else len(ps)
    return sum(p.default is p.empty and p.kind is not p.VAR_POSITIONAL for p in ps), most


def _is(thing, event, field):
    """Whether an event's field (bot, by, target) means this player or thing."""
    if not isinstance(thing, dict):
        raise Wrong(f"needs a player or something a step made, not {expect.show(thing)}")
    if "lives" in thing:
        return any(event.get("start") == x["start"] and event.get(field) == (x["bot"] if field == "bot" else x["entity"]) for x in thing["lives"])
    if "entity" not in thing:
        raise Wrong(f"needs a player or something a step made, not {expect.show(thing)}")
    return event.get(field) == thing["entity"] and thing.get("start") in (None, event.get("start"))


def _counted(record, name, test):
    """The events of a kind that only the agent tells, or an Unseen when no agent was there to tell."""
    if not record.agent or not any(e.get("from") == "agent" for e in record.events):
        return Unseen(f"nobody tells {name}: it needs the mod {AGENT} on the server")
    return [e for e in record.events if e["event"] == name and test(e)]


@function
def hits(record, target, by=None):
    """How many hits the server took for this target, all or only those of one attacker."""
    got = _counted(record, "hit.done", lambda e: _is(target, e, "target") and (by is None or _is(by, e, "by")))
    return got if isinstance(got, Unseen) else len(got)


@function
def damage(record, target, by=None):
    """The sum of the damage of those hits."""
    got = _counted(record, "hit.done", lambda e: _is(target, e, "target") and (by is None or _is(by, e, "by")))
    return got if isinstance(got, Unseen) else sum(e["damage"] for e in got)


@function
def swings(record, who):
    """How many blows this player made, whether they hit or not. One that the game never began does not count."""
    got = _counted(record, "swing.done", lambda e: _is(who, e, "bot") and e.get("started") is not False)
    return got if isinstance(got, Unseen) else len(got)


@function
def count(record, event, where=None):
    """How many events of this name came: count("bot.left") or count("hit.done", "damage > 20")."""
    tree = expect.parse(where) if where else None
    return sum(1 for e in record.events if e["event"] == event and (tree is None or expect.value(tree, record.scope(e)) is True))


@function
def lines(record, mod, kind, start=None):
    """What a mod wrote as "KIND {json}", or KIND and a text, as a list. A word and a colon may stand before KIND."""
    out = []
    for n in record.starts(start):
        out += seen.of(seen.records(record.log(n) or "", mod), kind)
    if any(x is None for x in out):
        return Unseen(f"a line {mod}: {kind} cannot be read")
    return out


@function
def said(record, text, start=None):
    """How many lines of kiln.log contain this text."""
    return sum(text in line for n in record.starts(start) for line in (record.log(n) or "").splitlines())


@function
def errors(record, start=None):
    """Kiln's error lines, as a list of texts."""
    return [x for n in record.starts(start) for x in seen.lines_of(record.log(n) or "", "E")]


@function
def warnings(record, start=None):
    """Kiln's warnings, as a list of texts."""
    return [x for n in record.starts(start) for x in seen.lines_of(record.log(n) or "", "W")]


@function
def row(record, name, start=None):
    """The state of a capability row: "available" or why not. Without a start, the newest one."""
    start = start or record.start
    got = record.json(start, "capabilities.json")
    if got is None:
        return Unseen(f"start {start} left no list of capability rows")
    return next((c["state"] for c in got["capabilities"] if c["name"] == name), "absent")


@function
def world(record, start=None):
    """The world a start loaded: { id, revision }. Without a start, the newest one."""
    got = seen.loaded(record.log(start or record.start) or "")
    return dict(id=got[0], revision=got[1]) if got else Unseen("this start did not load exactly one world")


@function
def saved(record, start=None):
    """The revisions of the world that were written, as a list."""
    return [r for n in record.starts(start) for r in seen.written(record.log(n) or "")]


@function
def item_count(record, slots, item):
    """How many of an item are in a list that `inventory` or `chest` kept."""
    if not isinstance(slots, list) or not all(isinstance(s, dict) and "count" in s for s in slots):
        raise Wrong("needs what inventory or chest gave")
    return sum(s["count"] for s in slots if item in (s.get("name"), s.get("item")))


@function
def seen_(record, value):
    """Whether the value was observed at all: the one question that an unobserved value answers."""
    return not isinstance(value, Unseen)


def _numbers(xs):
    if len(xs) == 1 and isinstance(xs[0], list):
        xs = xs[0]
    if not all(isinstance(x, (int, float)) and not isinstance(x, bool) for x in xs):
        raise Wrong("needs numbers")
    return xs


@function
def len_(record, x):
    """How many entries a list, a record or a text has."""
    if not isinstance(x, (list, dict, str)):
        raise Wrong(f"needs a list, a record or a text, not {expect.show(x)}")
    return len(x)


@function
def sum_(record, *xs):
    """The sum of a list of numbers, or of its arguments."""
    return sum(_numbers(xs))


@function
def min_(record, *xs):
    """The smallest number."""
    xs = _numbers(xs)
    return min(xs) if xs else Unseen("the smallest of nothing")


@function
def max_(record, *xs):
    """The largest number."""
    xs = _numbers(xs)
    return max(xs) if xs else Unseen("the largest of nothing")


@function
def abs_(record, x):
    """A number without its sign."""
    return abs(_numbers([x])[0])


@function
def round_(record, x, digits=0):
    """A number with so many digits behind the point."""
    out = round(_numbers([x])[0], int(digits))
    return int(out) if digits == 0 else out


@function
def near(record, a, b, within):
    """Whether two numbers, or two places, are at most this far apart."""
    if isinstance(a, list) and isinstance(b, list) and len(a) == len(b):
        return sum((x - y) ** 2 for x, y in zip(_numbers(a), _numbers(b))) ** 0.5 <= within
    _numbers([a, b, within])
    return abs(a - b) <= within


@function
def first(record, xs):
    """The first entry of a list."""
    return xs[0] if xs else Unseen("the first of nothing")


@function
def last(record, xs):
    """The last entry of a list."""
    return xs[-1] if xs else Unseen("the last of nothing")


# ---- the verdict --------------------------------------------------------------------------------------------------------------

def answer(asked, record, functions=None):
    """One [[fact]] or [[control]]: { id, expect, ok, found }. ok is true, false, or null when it was not observed.
    Raises Wrong when the expression does not fit what it looks at: the scenario is wrong then."""
    scope = record.scope(functions=functions)
    try:
        ok, found = expect.judge(expect.parse(asked["expect"]), scope)
    except Wrong as exc:
        raise Wrong(f"{asked['id']!r}: {asked['expect']!r}: {exc}") from None
    except RecursionError:
        raise Wrong(f"{asked['id']!r}: too deep") from None
    notes = "; ".join(dict.fromkeys(scope.notes))
    return dict(id=asked["id"], expect=asked["expect"], ok=None if isinstance(ok, Unseen) else ok,
                found=notes if notes and (ok is not True or not found) else found)


FAULTS = "Kiln caught no fault"


def answers(scenario, record, functions=None):
    """(facts, controls) of a run. That nothing faulted is a fact of every scenario."""
    n = sum(e["event"] == "fault" for e in record.events)
    texts = list(dict.fromkeys(f"{e.get('mod')}: {e.get('text')}" for e in record.events if e["event"] == "fault"))
    facts = [answer(f, record, functions) for f in scenario.facts]
    if not scenario.faults:
        facts.append(dict(id=FAULTS, expect='count("fault") == 0', ok=n == 0, found="; ".join(texts[:3]) or 'count("fault") is 0'))
    return facts, [answer(c, record, functions) for c in scenario.controls]


def _some(asked):
    return "; ".join(f"{a['id']}: {a['found']}" for a in asked[:4]) + (f"; {len(asked) - 4} more" if len(asked) > 4 else "")


def decide(end, why, facts, controls, clean=True, steady=None, needs_steady=False, reference=None):
    """(verdict, message). The order is the point: whatever could make the facts worthless is asked first.

    end: how the run ended.
        done       every step was played
        stopped    somebody stopped it
        broken     the scenario, its script or its mods are wrong
        machine    the machine, a part or the lab's machinery failed
        gone       the server did not come up, ended by itself or stopped answering
        early      a step did not get what it needs
    reference: for `gone`, what the reference start said: "up" (the last release starts here), "old" (it does not either),
        "bare" (not even the game without Kiln starts), or None: nobody asked.
    steady: server steps a second, or None when nobody counted.
    """
    if end == "stopped":
        return "STOPPED", why
    if end == "broken":
        return "BROKEN", why
    if end == "machine":
        return "INFRA", why
    wrong, blind = [f for f in facts if f["ok"] is False], [f for f in facts if f["ok"] is None]
    if end == "gone":
        if reference == "up":
            return "FAIL", f"{why}. The last release starts here"
        if reference == "old":
            return "UNSURE", f"{why}. So it is in the last release too"
        if reference == "bare":
            return "INFRA", f"{why}. Not even the game without Kiln starts here"
        return "UNSURE", f"{why}. Nobody asked whether the last release does it too: there is no reference start yet"
    off = [c for c in controls if c["ok"] is not True]
    if end == "early":
        return "UNSURE", why + (f". Already seen to be wrong: {_some(wrong)}" if wrong and not off else "")
    if off:
        return "UNSURE", f"a control does not hold, so the facts say nothing: {_some(off)}"
    if needs_steady and (steady is None or steady < STEADY):
        return "UNSURE", (f"the server made {steady:.0f} steps a second and the scenario needs {STEADY:.0f}" if steady is not None
                          else "nobody counted the server's steps, and the scenario needs a steady server")
    if wrong:
        return "FAIL", _some(wrong) + (f". Also not seen: {_some(blind)}" if blind else "")
    if blind:
        return "UNSURE", f"not seen: {_some(blind)}"
    if not clean:
        return "UNSURE", "the facts hold, but the server did not stop by itself when asked"
    return "PASS", f"{len(facts)} facts hold" + (f", {len(controls)} controls too" if controls else "")


def again(verdict):
    """Whether this verdict gets a second try, and of what kind."""
    return {"FAIL": "alone", "INFRA": "elsewhere"}.get(verdict)


def combine(results):
    """The runs of one scenario, oldest first, as one result: the last one, with the earlier ones in `tries`.

    Red and then green is no green: UNSURE, with both. Red twice is FAIL. An INFRA run never counts for or against."""
    *before, out = results
    out = dict(out, tries=[dict(verdict=r["verdict"], exit=r["exit"], began=r["began"], wall_s=r["wall_s"], message=r.get("message", ""),
                                evidence=r.get("evidence")) for r in before])
    red = [r for r in before if r["verdict"] == "FAIL"]
    if red and out["verdict"] != "FAIL":
        out["message"] = f"red and then {out['verdict']}: first {red[0].get('message', '')}; then {out.get('message', '')}"
        if out["verdict"] in ("PASS", "INFRA"):  # green does not take the red back, and neither does a look that saw nothing
            out["verdict"] = "UNSURE"
    return out

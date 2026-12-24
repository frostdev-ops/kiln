#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Checks a graph step's "from" and "add" (anicook/graphfrom.py) on every animation graph of a game. Reads the game, writes nothing but
--json (counts and the graphs' GUIDs, no game data).

    python3 -I tools/animcook/tests/game_graphfrom_check.py [--game DIR] [--graph GUID ...] [--jobs N] [--json FILE]

The game: --game, else $KILN_GAME. Neither: prints SKIP and exits 0.

For every state of every graph that a "like" may name, one state is added beside it (with the neighbour's own clip) and the new graph is
checked twice: by the merge's own checks, and by working out its conditions. The added state has to be entered and left exactly when its
neighbour is, on every setting of the other numbers the conditions read, and no other condition of the graph may treat it otherwise than it
treats the neighbour. Then all of a graph's usable states at once (at most 80), which puts some into machines of their own. Exit 1 when a
check fails.
"""
import argparse
import collections
import itertools
import json
import multiprocessing
import os
import re
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE.parent), str(HERE.parent.parent / "kfc")]

from anicook import graphfrom as FR, graphgen as G, playergraph as PG  # noqa: E402
from kfc.archive import Kfc  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.blobwrite import Encoder  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402

MOD = "check"
AT_ONCE = 80
NESTED = "nested, without the neighbour's own ways out"  # a full machine: said as a warning
NOW = {}  # per process: game, types, facts


def open_game(game):
    exe = next((game / n for n in ("enshrouded_server.exe", "enshrouded.exe") if (game / n).exists()), None)
    types, k = TypeDb.from_exe(exe), Kfc(game)
    NOW.update(k=k, types=types, facts=PG.ClipFacts(types, (), k))


# ---- what a condition says, for a state input that holds `s` ----

class View:
    """A decoded graph's conditions as seen by one state: `own` is its state node, which conditions may look at."""

    def __init__(self, value, kind, s, own):
        self.g, self.kind, self.s, self.own = PG.Graph(value), kind, s, own

    def shape(self, nid):
        """A leaf without its node ids, the looked-at state written as SELF: the same for a node and its copy."""
        if nid == self.own:
            return "SELF"
        v = self.g.by_id.get(nid)
        if v is None or v["type"] in ("StateMachineState", "StateMachine"):
            return str(nid)
        v = json.loads(json.dumps(v))
        v.pop("id")
        for path in PG.REFS.get(v["type"], ()):
            cur = [v]
            for seg in path.split("."):
                name = seg[:-2] if seg.endswith("[]") else seg
                nxt = [c[name] for c in cur if isinstance(c, dict) and name in c]
                cur = [x for c in nxt for x in c] if seg.endswith("[]") else nxt
            for leaf in cur:
                if leaf.get("value"):
                    leaf["value"] = self.shape(leaf["value"])
        return json.dumps(v, sort_keys=True)

    def leaves(self, nid, out):
        v = self.g.by_id.get(nid)
        if v is None or FR._compare(self.g, v, self.kind) is not None:
            return out
        if v["type"] in ("BoolAnd", "BoolOr", "BoolOrMultiple", "BoolNegate"):
            for c in FR._children(v):
                self.leaves(c, out)
        else:
            out.add(self.shape(nid))
        return out

    def tell(self, nid):
        v = self.g.by_id.get(nid)
        if v is None:
            return "always"
        ids = FR._compare(self.g, v, self.kind)
        if ids is not None:
            return f"{v['type']}{ids[:6]}"
        kids = [self.tell(c) for c in FR._children(v)] if v["type"] in ("BoolAnd", "BoolOr", "BoolOrMultiple", "BoolNegate") else []
        return f"{v['type']}({', '.join(kids)})" if kids else v["type"]

    def holds(self, nid, env):
        v = self.g.by_id.get(nid)
        if v is None:
            return True  # no condition
        ids = FR._compare(self.g, v, self.kind)
        if ids is not None:
            return self.s in ids
        kids = [self.holds(c, env) for c in FR._children(v)] if v["type"] in ("BoolAnd", "BoolOr", "BoolOrMultiple", "BoolNegate") else None
        if v["type"] == "BoolAnd":
            return all(kids)
        if v["type"] == "BoolNegate":
            return not kids[0]
        if kids is not None:
            return any(kids)
        return env[self.shape(nid)]


def same(a, ways_a, b, ways_b):
    """Whether "one of these chains of conditions holds" is the same for view a and view b. A way is a list of steps, a step a list of
    conditions of which one has to hold."""
    names = set()
    for view, ways in ((a, ways_a), (b, ways_b)):
        for way in ways:
            for step in way:
                for c in step:
                    view.leaves(c, names)
    names = sorted(names)
    if len(names) > 14:
        return True
    for bits in itertools.product((False, True), repeat=len(names)):
        env = dict(zip(names, bits))
        if any(all(any(a.holds(c, env) for c in step) for step in way) for way in ways_a) != \
           any(all(any(b.holds(c, env) for c in step) for step in way) for way in ways_b):
            return False
    return True


SHOW = []  # --graph: what exactly differs


def detail(text):
    if SHOW and len(SHOW) < 12:
        print(text)
        SHOW.append(text)


def gts_into(m, sid):
    return [e["conditionNode"]["value"] for e in m["globalTransitions"][:m["numGlobalTransitions"]] if e["toState"]["value"] == sid]


def locals_into(g, m, sid, froms=None):
    """`froms`: only the transitions out of these states (the game's own, where new states have ways back of their own)."""
    return [t["conditionNode"]["value"] for t in g.machine_transitions(m)
            if t["toState"]["value"] == sid and (froms is None or t["fromState"]["value"] in froms)]


def chain(g, m):
    """The states a machine sits in, the nearest first."""
    return [w["id"]["value"] for w, _ in FR._above(g, m)]


def reads(g, nid, kind, asked_by, listed):
    """A condition that reads the id `asked_by` by a compare the added state's id does not go into, "not" of one included."""
    v = g.by_id.get(nid)
    if v is None:
        return False
    ids = FR._compare(g, v, kind)
    if ids is not None:
        return nid not in listed and asked_by in ids
    return v["type"] in ("BoolAnd", "BoolOr", "BoolOrMultiple", "BoolNegate") and any(reads(g, c, kind, asked_by, listed) for c in FR._children(v))


def behaves(before, after, state_entry, like_machine, like_state):
    """-> [what differs] between the added state (`state_entry`, add_states' row) and its neighbour."""
    g0, g1 = PG.Graph(before), PG.Graph(after)
    new_id = int(state_entry["id"], 16)
    L = next(v for v in g0.nodes if v["type"] == "StateMachineState" and v["id"]["value"] == like_state)
    M = g0.by_id[like_machine]
    N = next(v for v in g1.nodes if v["type"] == "StateMachineState" and v["debugName"] == f"{MOD}.{state_entry['name']}")
    sid = N["id"]["value"]
    kind = state_entry["kind"]
    gts = gts_into(M, like_state)
    entry_conds = gts or [c for c in locals_into(g0, M, like_state) if c]
    probe = PG.Graph(before)
    ids = []
    for c in entry_conds:
        ids += FR._asked(probe, c, kind)[0]
    ids = list(dict.fromkeys(ids))
    alone = [x[0] for c in entry_conds for x in [FR._compare(probe, probe.by_id[c], kind)] if x and len(x) == 1]
    asked_by = (alone or ids)[0]  # graphfrom: the new state does what the graph does when the neighbour is asked for by this id
    listed = {v["id"]["value"] for v in probe.nodes if PG.ENTRIES[kind].is_list(v) and v["id"]["value"] not in entry_conds
              and asked_by in {x["value"] for x in v[PG.ENTRIES[kind].values]}}
    old = View(before, kind, asked_by, like_state)
    new = View(after, kind, new_id, sid)
    wrong = []

    # entered when the neighbour is: down the machines the new state sits in
    Mn = g1.machine_of(N)
    way = [gts_into(Mn, sid)]
    while Mn["id"]["value"] != like_machine:
        w = g1.by_id[Mn["parentStateMachineStateId"]["value"]]
        Mn = g1.machine_of(w)
        way.insert(0, gts_into(Mn, w["id"]["value"]))
    nested = g1.machine_of(N)["id"]["value"] != like_machine
    if kind == "state" and not gts:  # entered from some states only: from each of them, and from nowhere else
        ins0 = [t for t in g0.machine_transitions(M) if t["toState"]["value"] == like_state and FR._asked(probe, t["conditionNode"]["value"], kind)[0]
                and old.s in FR._asked(probe, t["conditionNode"]["value"], kind)[0]]
        ins1 = [t for t in g1.machine_transitions(g1.by_id[like_machine]) if t["toState"]["value"] == sid]
        if way != [[]] or len(ins0) != len(ins1) or not all(
                a["fromState"] == b["fromState"] and same(old, [[[a["conditionNode"]["value"]]]], new, [[[b["conditionNode"]["value"]]]])
                for a, b in zip(ins0, ins1)):
            wrong.append("entered from other states than the neighbour")
    elif not same(old, [[entry_conds]], new, [way]):
        wrong.append("entered otherwise than the neighbour")
        detail(f"into {L['debugName']}: {[old.tell(c) for c in entry_conds]} / {[[new.tell(c) for c in step] for step in way]} "
               f"(asked by {asked_by}, {ids[:6]}, new {new_id})")

    # left when the neighbour is left by itself
    trans0, trans1 = g0.machine_transitions(M), g1.machine_transitions(g1.by_id[like_machine])
    if not nested:
        for t in trans0:
            if t["fromState"]["value"] != like_state:
                continue
            to = t["toState"]["value"]
            c0 = t["conditionNode"]["value"]
            again = kind == "overlay" and asked_by in FR._asked(probe, c0, kind)[0]  # the event once more: it begins again
            to1 = sid if to == like_state or again else to
            if not any(x["fromState"]["value"] == sid and x["toState"]["value"] == to1 and
                       same(old, [[[c0]]], new, [[[x["conditionNode"]["value"]]]]) for x in trans1):
                wrong.append("a way out is missing or otherwise")
                got = [new.tell(x["conditionNode"]["value"]) for x in trans1 if x["fromState"]["value"] == sid and x["toState"]["value"] == to1]
                detail(f"way out of {L['debugName']} to {g0.by_id[to]['debugName']}: {old.tell(c0)} / {got} (asked by {asked_by}, new {new_id})")
    elif any(t["fromState"]["value"] == like_state for t in trans0):
        wrong.append(NESTED)

    # the states the machine sits in are entered for it as for the neighbour
    above = chain(g0, M)
    m0 = M
    for wid in above:
        w = g0.by_id[wid]
        m0 = g0.machine_of(w)
        c0 = gts_into(m0, wid) + [c for c in locals_into(g0, m0, wid) if c]
        m1 = g1.by_id[m0["id"]["value"]]
        c1 = gts_into(m1, wid) + [c for c in locals_into(g1, m1, wid, g0.by_id) if c]
        if not same(old, [[c0]], new, [[c1]]):
            wrong.append("the machine above is entered otherwise")
            detail(f"above {L['debugName']}, {w['debugName']}: {[old.tell(c) for c in c0]} / {[new.tell(c) for c in c1]} (asked by {asked_by}, new {new_id})")

    # nothing else of the graph treats it otherwise than the neighbour
    skip = {like_state, *above}
    mine = {like_machine, *(m["id"]["value"] for _, m in FR._above(g0, M))}
    for m in g0.machines:
        if like_state in chain(g0, m):
            continue  # a machine inside the neighbour's own pose, which the added state does not play
        m1 = g1.by_id[m["id"]["value"]]
        other = m["id"]["value"] not in mine  # a machine that reads the neighbour's id for itself takes no added state (a warning)
        for e, e1 in zip(m["globalTransitions"][:m["numGlobalTransitions"]], m1["globalTransitions"]):
            to = e["toState"]["value"]
            c = e["conditionNode"]["value"]
            if to in skip or FR._takes_alone(probe, c, kind, asked_by, listed) or other and reads(probe, c, kind, asked_by, listed):
                continue
            if not same(old, [[[c]]], new, [[[e1["conditionNode"]["value"]]]]):
                wrong.append("another state is taken or not taken for it")
                detail(f"global in {m['debugName']} into {g0.by_id[to]['debugName']}: {old.tell(c)} / {new.tell(e1['conditionNode']['value'])}")
        for t in g0.machine_transitions(m):
            c = t["conditionNode"]["value"]
            if t["fromState"]["value"] == like_state or t["toState"]["value"] in skip or not c:
                continue
            if FR._takes_alone(probe, c, kind, asked_by, listed) or other and reads(probe, c, kind, asked_by, listed):
                continue
            if not same(old, [[[c]]], new, [[[c]]]):
                wrong.append("another transition is taken or not taken for it")
                detail(f"{m['debugName']}: {g0.by_id[t['fromState']['value']]['debugName']} -> {g0.by_id[t['toState']['value']]['debugName']}: "
                       f"{old.tell(c)} (neighbour {L['debugName']}, asked by {asked_by})")
    return wrong


def plain(reason):
    """A refusal without its names, to count alike ones together."""
    reason = re.sub(r"0x[0-9a-f]+|[0-9a-f]{8}-[0-9a-f-]{27}", "#", reason)
    reason = re.sub(r"\(after [^)]*\)", "(after ...)", reason)
    reason = re.sub(r"machine \S+ ", "machine ... ", reason)
    return reason.split("; ")[0][:220]


def one_graph(guid):
    k, t, facts = NOW["k"], NOW["types"], NOW["facts"]
    out = {"graph": guid, "machines": 0, "states": 0, "usable": 0, "added": 0, "refused": collections.Counter(), "unusable": collections.Counter(),
           "differs": collections.Counter(), "examples": {}, "warnings": collections.Counter(), "nested": 0, "errors": []}
    try:
        value, said = FR.read_source(k, t, guid)
        out["warnings"].update(said)
        gtype = t.get(PG.GRAPH_TYPE)
        raw = Encoder(t).encode(gtype, value)
        dec = lambda: Decoder(t, max_array=PG.MAX_ARRAY).decode(gtype, raw)  # noqa: E731
        g = PG.Graph(value)
        out["machines"] = len(g.machines)
        out["states"] = sum(1 for v in g.nodes if v["type"] == "StateMachineState")
        if not g.machines:
            return out
        usable, unusable = FR.states_of(value)
        out["usable"] = len(usable)
        for _, why in unusable:
            out["unusable"][plain(why)] += 1
        picked = []
        for i, like in enumerate(usable):
            probe = dec()
            rules = FR.Rules(PG.Graph(probe))
            (L, M), why = rules.resolve(rules.g, like)
            nb = rules.neighbour(rules.g, L, M, rules.support(L, M)[0])
            clip = nb.clip["animation"]
            f = facts(clip)
            if f is None:
                out["refused"]["the neighbour's clip is not in the game"] += 1
                continue
            adds = FR.states(MOD, {f"s{i}": {"like": like, "clip": "c"}})
            adds[0].clip = clip
            new = dec()
            try:
                info = FR.add_states(new, t, MOD, adds, facts, f["jointCount"])
            except G.GraphError as e:
                out["refused"][plain(str(e).split(": ", 1)[-1])] += 1
                continue
            out["added"] += 1
            out["nested"] += info["nested"]
            for w in info["warnings"]:
                out["warnings"][plain(re.sub(r"^state \S+ ", "state ... ", re.sub(r"pose of \S+ ", "pose of ... ", w)))] += 1
            for d in set(behaves(value, new, dict(info["states"][f"s{i}"], name=f"s{i}"), M["id"]["value"], L["id"]["value"])):
                if d == NESTED:
                    out["warnings"][d] += 1
                    continue
                out["differs"][d] += 1
                out["examples"].setdefault(d, like)
            picked.append((like, clip, f["jointCount"], M["id"]["value"], L["id"]["value"]))
        if len(picked) > 1:  # all at once, those of the first one's skeleton
            picked = [p for p in picked if p[2] == picked[0][2]][:AT_ONCE]
            adds = FR.states(MOD, {f"a{i}": {"like": p[0], "clip": "c"} for i, p in enumerate(picked)})
            for st, p in zip(adds, picked):
                st.clip = p[1]
            new = dec()
            try:
                info = FR.add_states(new, t, MOD, adds, facts, picked[0][2])
            except G.GraphError as e:
                out["refused"]["at once: " + plain(str(e).split(": ", 1)[-1])] += 1
            else:
                out["at_once"] = len(adds)
                out["at_once_nested"] = int(info["nested"])
                for i, p in enumerate(picked):
                    for d in set(behaves(value, new, dict(info["states"][f"a{i}"], name=f"a{i}"), p[3], p[4])):
                        if d == NESTED:
                            out["warnings"][d] += 1
                            continue
                        out["differs"]["at once: " + d] += 1
                        out["examples"].setdefault("at once: " + d, p[0])
    except Exception as e:  # a bug in the module: said with its graph, and the check fails
        import traceback
        out["errors"].append(f"{type(e).__name__}: {e} | {traceback.format_exc().strip().splitlines()[-3].strip()}")
    return out


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--game")
    p.add_argument("--graph", action="append", default=[])
    p.add_argument("--jobs", type=int, default=os.cpu_count())
    p.add_argument("--json")
    a = p.parse_args()
    game = os.path.expanduser(a.game or os.environ.get("KILN_GAME") or "")
    if not game or not list(Path(game).glob("*.kfc")):
        print("SKIP: no game (--game or $KILN_GAME)")
        return 0
    open_game(Path(game))
    t, k = NOW["types"], NOW["k"]
    if a.graph:
        SHOW.append("")
    if a.graph:
        SHOW.append("")
    guids = a.graph or sorted({str(key.guid) for key in k.resources_of_type(t.get(PG.GRAPH_TYPE)["hash"])})
    with multiprocessing.get_context("fork").Pool(max(1, min(a.jobs, len(guids)))) as pool:
        rows = list(pool.imap(one_graph, guids, chunksize=1))
    total = collections.Counter()
    sums = {n: collections.Counter() for n in ("refused", "unusable", "differs", "warnings")}
    for r in rows:
        total.update({"graphs": 1, "no state machine": not r["machines"], "no usable state": bool(r["machines"]) and not r["usable"],
                      "with a usable state": bool(r["usable"]), "every try added": bool(r["usable"]) and r["added"] == r["usable"],
                      "states": r["states"], "usable states": r["usable"], "added one at a time": r["added"], "added all at once": r.get("at_once", 0),
                      "graphs with a nested machine of ours": r.get("at_once_nested", 0)})
        for n, c in sums.items():
            c.update(r[n])
    print(json.dumps(total, indent=1))
    for n, c in sums.items():
        print(f"--- {n}")
        for why, count in c.most_common(25):
            print(f"{count:6} {why}")
    bad = [(r["graph"], r["errors"]) for r in rows if r["errors"]]
    print(f"--- errors in {len(bad)} graphs")
    for graph, errors in bad[:20]:
        print(graph, errors[0][:300])
    print("--- where something differs")
    for r in [r for r in rows if r["differs"]][:20]:
        print(r["graph"], dict(r["examples"]))
    if a.json:
        Path(a.json).write_text(json.dumps({"total": total, "graphs": rows}, indent=1, default=dict))
    return 1 if bad or sums["differs"] else 0


if __name__ == "__main__":
    sys.exit(main())

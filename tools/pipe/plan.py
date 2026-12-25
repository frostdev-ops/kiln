# SPDX-License-Identifier: MIT
"""What a target would do, and why: each step's key, whether its result is stored, how long it takes. Builds and changes nothing."""
import dataclasses
import heapq
import json
import os
import statistics

import graph as graphs
import keys
from execute import OVERSELL, PATIENCE_S, no_private
from formats import EXIT, PipeError


@dataclasses.dataclass
class Row:
    step: graphs.Step
    key: str | None          # None: known when its dependencies are made
    action: str              # run | take
    because: str
    est_s: float
    measured: bool           # est_s comes from real results


@dataclasses.dataclass
class Plan:
    target: str
    rows: list
    missing: list            # [(exit code, text)]
    unnamed: list
    unnamed_rule: str
    seconds: float


def estimate(store, step, cls):
    """Median of the last five passes on this class of machine, else on any, else est_s."""
    for want in (cls, None):
        found = [r["wall_s"] for r in store.last(step.name, 5, verdict="PASS", cls=want) if r["reused_from"] is None]
        if found:
            return statistics.median(found), True
    return step.est_s, False


def choose(graph, target, only=()):
    """The steps of a target, or of the named ones among them."""
    steps = graph.wanted(target)
    if not only:
        return steps
    inside = {s.name for s in steps}
    names = {}
    for o in only:
        for s in graph.wanted(o):
            if s.name not in inside:
                raise PipeError(f"--only {o}: {s.name} is not part of {target}")
            names[s.name] = s
    return [s for s in steps if s.name in names]


def hash_inputs(steps, folders, threads):
    """Reads the files of the input folders that these steps name."""
    wanted = {}
    for s in steps:
        for name, paths in s.inputs:
            wanted.setdefault(name, set()).update(paths)
    for name, paths in wanted.items():
        folders[name].hash(sorted(paths), threads)
    return {name: keys.key_of(json.dumps([[p, folders[name].files[p][0], folders[name].sums[p]] for p in sorted(paths)]).encode())
            for name, paths in wanted.items()}


def make(graph, target, steps, tree, folders, store, machine, fresh=False, keep_unnamed=True):
    """Call hash_inputs first."""
    rows, digests, missing = [], {}, []
    for s in steps:
        key, material = None, None
        if all(d in digests for d in s.deps):
            material = keys.material(s, tree, folders, digests, image=keys.image_of(s, machine.name))
            key = keys.key_of(material)
        old = store.result(s.name, key) if key else None
        est, measured = estimate(store, s, machine.cls)
        if s.problem:
            missing.append((EXIT["BROKEN"], f"{s.name}: {s.problem}"))
        lacks = [n for n in s.needs if not machine.offers(n)]
        if s.reused and old and not fresh and store.usable(old):
            digests[s.name] = old["digest"]
            rows.append(Row(s, key, "take", f"stored: made on {old['machine']}, {old['began']}", 0.0, True))
            continue
        if lacks:
            missing.append((EXIT["INFRA"], f"{s.name}: this machine does not offer {', '.join(lacks)}; start it on one that does, or add --has"))
        lacks = [n for n in s.private if not os.environ.get(n)]
        if lacks:
            missing.append((EXIT["INFRA"], f"{s.name}: {no_private(lacks)}"))
        if key is None:
            because = "after " + ", ".join(d for d in s.deps if d not in digests)[:60]
        elif fresh:
            because = "--fresh"
        elif s.reused:
            because = what_changed(store, s, material)
        elif old:
            because = f"always runs; {'passed' if old['verdict'] == 'PASS' else old['verdict']} for these inputs on {old['machine']}, {old['began']}"
        else:
            because = "always runs"
        rows.append(Row(s, key, "run", because, est, measured))
        if not s.out and s.kind in ("check", "lab"):  # nothing comes out of it, so what waits for it has a key all the same
            digests[s.name] = keys.key_of(b"[]")
    seconds, impossible = forecast(rows, machine)
    missing += [(EXIT["INFRA"], f"{s.name}: needs {s.ram_gb:g} GB of memory, this machine has {machine.ram_gb:g} for the engine") for s in impossible]
    if graph.unnamed and graph.unnamed_rule == "fail":
        shown = ", ".join(graph.unnamed[:5]) + (f" and {len(graph.unnamed) - 5} more" if graph.unnamed[5:] else "")
        missing.append((EXIT["BROKEN"], f"no step's src names {shown}: add it to the step that reads it, or to [unused] in {graphs.STEPS_FILE} with the reason"))
    return Plan(target, rows, missing, graph.unnamed, graph.unnamed_rule, seconds)


def what_changed(store, step, material):
    """Why a stored result does not fit: the first differences to the newest one."""
    last = store.last(step.name)
    if not last:
        return "never made here"
    before = store.read(last[0]["key"])
    if before is None:
        return "its last inputs are no longer known"
    if last[0]["key"] == keys.key_of(material):
        return "its last result was " + last[0]["verdict"] if last[0]["verdict"] != "PASS" else "an output of it is gone from the store or damaged"
    lines = keys.differences(json.loads(before), json.loads(material))
    return "; ".join(lines[:2]) + (f" and {len(lines) - 2} more" if lines[2:] else "")


def forecast(rows, machine):
    """(seconds, steps that never fit): the engine's own rule played through with the estimates."""
    ways, by_name = {}, {r.step.name: r for r in rows}
    for r in reversed(rows):
        ways[r.step.name] = ways.get(r.step.name, 0.0) + r.est_s
        for d in r.step.deps:
            ways[d] = max(ways.get(d, 0.0), ways[r.step.name])
    impossible = [r.step for r in rows if r.action == "run" and r.step.ram_gb > machine.ram_gb]
    left = {r.step.name: set(r.step.deps) for r in rows if r.step not in impossible}
    done = {r.step.name for r in rows if r.action == "take"} | {s.name for s in impossible}
    left = {n: d - done for n, d in left.items() if n not in done}
    cores, ram, now, running, held = int(machine.cores * OVERSELL), machine.ram_gb, 0.0, [], {}
    while left or running:
        for n in sorted((n for n, d in left.items() if not d), key=lambda n: -ways[n]):
            s = by_name[n].step
            want = min(s.cores, machine.cores)
            grant = min(want, cores)
            if grant >= (want + 1) // 2 and s.ram_gb <= ram:
                cores, ram = cores - grant, ram - s.ram_gb
                heapq.heappush(running, (now + by_name[n].est_s, n, grant, s.ram_gb))
                del left[n]
            elif now - held.setdefault(n, now) > PATIENCE_S:
                break
        if not running:
            break
        now, n, grant, gb = heapq.heappop(running)
        cores, ram = cores + grant, ram + gb
        for d in left.values():
            d.discard(n)
    return now, impossible

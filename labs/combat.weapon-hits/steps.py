# SPDX-License-Identifier: MIT
"""Blows with each weapon, first while no mod listens to hits and then while one does.

What `blows` keeps is { weapon: { alone: BLOWS, beside: BLOWS } }, alone and beside a listener. BLOWS is { asked, begun, hits, heard, why }:
how many blows were asked for, how many the game began, how many hits on the target its server took, how many of them the listening mod
heard, and why one did not begin.
"""
from datetime import datetime

from lab import seen

HALVES = {"alone": "off", "beside": "on"}
TRIES = 2  # a weapon can pass its target within one long step, whatever mods there are. So blows that miss on a slow server or in a save are struck once more
SLOW = 50  # server steps a second


def _listen(lab, who, half):
    """The mod hit-listener listens to every hit, or no mod does. Kiln looks at it once a step, so two steps after the mod said so it is so.
    What came until then is read, so that no late hit of the half before counts for this one."""
    lab.do("command", who.name, line=f"listen {HALVES[half]}")
    lab.wait("hit-listener.listening", where=f"on == {'true' if half == 'beside' else 'false'}", within_s=5)
    lab.settle(2)
    lab.read()


def _slow(events):
    """Whether the server was slow, or saved the world, between the marks before and after these blows."""
    marks = [e for e in events if e["event"] == "mark"]
    a, b = marks[0], marks[-1]
    seconds = (datetime.fromisoformat(b["utc"]) - datetime.fromisoformat(a["utc"])).total_seconds()
    return b["step"] - a["step"] < SLOW * seconds or any(e["event"] == "world.saved" for e in events)


def blows(lab, who, at, weapons, times, needs=()):
    """The player strikes `times` times with each weapon, in both halves."""
    for item in needs:
        lab.do("arm", who.name, item=item)
    target, out = lab.entity(at), {}
    number = getattr(target, "entity", target)
    for name, item in weapons.items():
        lab.do("arm", who.name, item=item)
        out[name] = {}
        for half in HALVES:
            _listen(lab, who, half)
            for _ in range(TRIES):
                since = lab.mark_here()
                lab.mark(f"{name} {half}")
                lab.do("swing", who.name, at=at, times=times)
                lab.came("swing.done", where=f"bot == {who.bot.id}", count=times, within_s=14 * times + 12, since=since)  # the longest that the agent tries
                these = f"by == {who.bot.entity} and target == {number}"
                hits = lab.came("hit.done", where=these, count=times, within_s=2, since=since)  # a shot still flies
                heard = lab.came("hit-listener.heard", where=these, count=times, within_s=1, since=since) if half == "beside" else 0
                lab.mark(f"{name} {half} done")
                lab.came("mark", count=2, within_s=5, since=since)
                new = lab.record.events[since[0]:]
                done = [e for e in new if e["event"] == "swing.done" and e["bot"] == who.bot.id]
                out[name][half] = dict(asked=times, begun=sum(e["started"] for e in done), hits=hits, heard=heard,
                                       why=next((e["error"] for e in done if e.get("error")), ""))
                if hits >= times or not _slow(new):
                    break
    return out


def guard(lab, who, weapon, shield, attacker):
    """A creature strikes at the player's raised shield; how many blows the guard took, in each half."""
    lab.do("arm", who.name, item=weapon)
    lab.do("arm", who.name, item=shield)
    x, y, z = who.bot.position()
    foe, out = lab.labbot.spawn_fixture(attacker, x + 2.5, y + 0.3, z), {}
    for half in HALVES:
        _listen(lab, who, half)
        since = lab.mark_here()
        lab.ask("block", seconds=45, id=who.bot.id, on=True, target=foe)
        out[half] = lab.came("block.done", where=f"bot == {who.bot.id}", within_s=30, since=since)
    lab.ask("block", id=who.bot.id, on=False)
    lab.labbot.destroy(foe)
    return out


def landed(record, half, kept, *weapons):
    """Whether each blow with these weapons (all, when none is named) took health from the target, and beside a listener was heard by it:
    a hit that Kiln never held for the mod says nothing about hits that it holds."""
    j = seen.Facts()
    for name in weapons or kept:
        b = kept.get(name, {}).get(half)
        if not b:
            j.fact(f"{name}: not tried", None)
        elif b["begun"] < b["asked"]:
            j.fact(f"{name}: the game began {b['begun']} of {b['asked']} blows ({b['why'].partition(' (states: ')[0]})", None)  # the states are in the events
        else:
            j.fact(f"{name}: {b['hits']} hits of {b['asked']} blows" + (f", {b['heard']} heard by the mod" if half == "beside" else ""),
                   b["hits"] >= b["asked"] and (half == "alone" or b["heard"] >= b["asked"]))
    return j

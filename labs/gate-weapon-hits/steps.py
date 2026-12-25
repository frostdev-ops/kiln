# SPDX-License-Identifier: MIT
"""Blows with each weapon, first while no mod listens to hits and then while one does.

What `blows` keeps is { weapon: { alone: BLOWS, beside: BLOWS } }, alone and beside a listener. BLOWS is { asked, begun, hits, heard, again,
why }: how many blows were asked for, how many the game began, how many hits on the target its server took, how many of them the listening
mod heard, how often all of it was done again, and why one did not begin. What was done again stands in the result, health.struck_again.
"""
from datetime import datetime

from lab import seen

HALVES = {"alone": "off", "beside": "on"}
# A weapon can pass its target within one long step, whatever mods there are, so blows that missed are struck once more. Beside a listener only when
# the server was slow or the same weapon missed without a listener too: else a miss is what this scenario is there to find.
TRIES = 2
SLOW = 54  # server steps a second


def _listen(lab, who, half):
    """The mod hit-listener listens to every hit, or no mod does. Kiln looks at it once a step, so two steps after the mod said so it is so.
    What came until then is read, so that no late hit of the half before counts for this one."""
    lab.do("command", who.name, line=f"listen {HALVES[half]}")
    lab.wait("hit-listener.listening", where=f"on == {'true' if half == 'beside' else 'false'}", within_s=5)
    lab.settle(2)
    lab.read()


def _pace(events):
    """The server's steps a second between the marks before and after these blows."""
    marks = [e for e in events if e["event"] == "mark"]
    a, b = marks[0], marks[-1]
    seconds = (datetime.fromisoformat(b["utc"]) - datetime.fromisoformat(a["utc"])).total_seconds()
    return round((b["step"] - a["step"]) / max(seconds, 0.001), 1)


def _strike(lab, half, hands, targets, again):
    """Each of `hands` (player -> (weapon's name, how many blows)) strikes at its own target, all at once: weapon -> BLOWS."""
    since = lab.mark_here()
    lab.mark(f"{', '.join(name for name, _ in hands.values())} {half}")
    for player, (_, times) in hands.items():
        lab.do("swing", player, at=targets[player], times=times)
    out = {}
    for player, (name, times) in hands.items():
        bot, target = lab.players[player].bot, lab.entity(targets[player])
        lab.came("swing.done", where=f"bot == {bot.id}", count=times, within_s=14 * times + 12, since=since)  # the longest that the agent tries
        these = f"by == {bot.entity} and target == {getattr(target, 'entity', target)}"
        hits = lab.came("hit.done", where=these, count=times, within_s=2, since=since)  # a shot still flies
        heard = lab.came("hit-listener.heard", where=these, count=times, within_s=1, since=since) if half == "beside" else 0
        done = [e for e in lab.record.events[since[0]:] if e["event"] == "swing.done" and e["bot"] == bot.id]
        out[name] = dict(asked=times, begun=sum(e["started"] for e in done), hits=hits, heard=heard, again=again,
                         why=next((e["error"] for e in done if e.get("error")), ""))
    lab.mark(f"{half} done")
    lab.came("mark", count=2, within_s=5, since=since)
    return out, _pace(lab.record.events[since[0]:])


def blows(lab, weapons, targets, times, once=(), needs=None):
    """Each player strikes with each of their weapons, all players at the same time, in both halves. weapons: player -> { name: item }."""
    for player, items in (needs or {}).items():
        for item in items:
            lab.do("arm", player, item=item)
    out = {name: {} for mine in weapons.values() for name in mine}
    for n in range(max(map(len, weapons.values()))):
        now = {player: list(mine.items())[n] for player, mine in weapons.items() if n < len(mine)}
        for player, (_, item) in now.items():
            lab.do("arm", player, item=item)
        for half in HALVES:
            _listen(lab, lab.players[next(iter(weapons))], half)
            hands = {player: (name, 1 if name in once else times) for player, (name, _) in now.items()}
            for again in range(TRIES):
                got, pace = _strike(lab, half, hands, targets, again)
                for name, b in got.items():
                    out[name][half] = b
                hands = {player: (name, k) for player, (name, k) in hands.items()
                         if got[name]["hits"] < k and (half == "alone" or pace < SLOW or out[name]["alone"]["again"])}
                if not hands or again == TRIES - 1:
                    break
                for name, k in hands.values():
                    lab.record.health.setdefault("struck_again", []).append(f"{name} {half}: {got[name]['hits']} of {k} hit at {pace:g} steps a second")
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

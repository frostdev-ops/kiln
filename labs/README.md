# Server labs

A lab starts the game's real dedicated server with Kiln, lets bot players do something there and asks questions about what happened.
Each folder here is one scenario:

    labs/combat.hits/scenario.toml   what is set up, what is done, what must be true
    labs/combat.hits/steps.py        only when it needs steps or functions of its own
    labs/combat.hits/mods/<mod>/     lab mods that only this scenario uses (sources; the lab builds them)
    labs/combat.hits/files/          files that go into the server's folder as they lie there: mods of another loader, mods/<mod>/…
    labs/mods/<mod>/                 lab mods that several scenarios use; the repository's mods/tests/ are found too

    python3 -I tools/pipe/lab check                 is every scenario right? About a second, no server
    python3 -I tools/pipe/lab check --compile ID    builds its lab mods too
    python3 -I tools/pipe/lab run ID                plays it
    python3 -I tools/pipe/lab judge DIR             asks the questions again about a run that is over. --with DIR: other questions
    python3 -I tools/pipe/lab words                 every verb, function and event
    python3 -I tools/pipe/lab part list             the game, Wine and Kiln as this machine has them

`tools/pipe/pipe lab …` is the same command. `check` over all scenarios and the runner's own tests are steps too: `pipeline/checks/lab.toml`.

Start with `check`. It names file, line and the word you may have meant, and most mistakes end there instead of after four minutes.

## The scenario

```toml
schema  = 1
id      = "combat.hits"                      # the folder's name
about   = "Each blow of a sword hits once"
level   = "server"
touches = ["native/services/combat/**"]      # a change in these files makes this lab run
gate    = true                               # it guards a release
limit_s = 60                                 # all steps together, from the first one on

[server]
new     = true                               # or: world = "name", a world part
mods    = ["lab-agent", "many-hits"]
rows    = ["combat.damage-events"]           # capability rows that must be on

[[player]]
name  = "A"
kind  = "bot"
ready = "intro_over"                         # it is going to fight, so its first-time scene must be over

[[step]]
do       = "spawn"
template = "Animal_Turtle"
at       = { near = "A", by = [2, 0, 0] }
as       = "dummy"

[[step]]
who   = "A"
do    = "swing"
at    = "dummy"
times = 3
until = { event = "swing.done", count = 3, within_s = 10 }

[[fact]]
id     = "three blows hit three times"
expect = "hits(dummy) == 3"

[[control]]
id     = "three blows were made"
expect = "swings(A) == 3"
```

| Field | Meaning |
|---|---|
| `schema`, `id`, `about`, `level` | 1, the folder's name, one sentence, `"server"` |
| `touches` | files as in `pipeline/steps.toml`: `*` stays inside a folder, `**` crosses folders |
| `limit_s` | the time for all steps; when it is over the scenario ends as UNSURE |
| `gate` | true: one of the labs a release has to pass. It needs a `[[control]]` |
| `needs = ["steady"]` | the answer means nothing below 54 server steps a second: then it is UNSURE |
| `faults = "why"` | this scenario makes Kiln catch a fault on purpose. Without it "Kiln caught no fault" is one more fact of every scenario |
| `[server]` | exactly one of `new = true`, `world` and `save`; `mods`; `rows`; `kiln = "last"`: the first start has the last released Kiln; `config = { "kiln/config/x.json" = { … } }`, files written before the start (not the two with the lab's ports); `also = ["name"]`: files that are not in the repository, which `run --also name=FOLDER` brings, laid out as in the server's folder |
| `[[player]]` | `name`; `kind = "bot"`; `group` (`admin`, or `least`); `join = false`: comes with a `join` step; `ready`: `spawned` or `intro_over` |
| `[[step]]` | `do` and the verb's fields; `who`; `as`: a name for what it gives; `until`: goes on once an event or a line came, or after `within_s` |
| `[[fact]]` | what must be true |
| `[[control]]` | what must be true for the facts to mean anything: that the bot really struck, that the dog was there |

A place is `[x, y, z]` or `{ near = "A", by = [2, 0, 0] }`. The events are in [EVENTS.md](EVENTS.md).

**No sleeping.** A step that takes time names the event that ends it. `settle` lets the server make steps, `pause` is for the rare case
without an event and wants the reason, which `check` shows to everybody. When `until` does not come, the scenario goes on: the facts may
be red then, but they cannot make it green any more, and the result names the step. When `wait` or `probe` does not come, it ends there as
UNSURE.

## Verbs

"agent": needs the mod `lab-agent` in `[server] mods`. A field in brackets may be left out.

| Verb | Fields | What it does |
|---|---|---|
| `join` | who | the player joins; only for one with `join = false` |
| `leave` | who, [drop] | the player logs out, or with `drop = true` is cut off |
| `own_game` (agent) | who | the player's own game has Kiln in this start and brings nothing. Without it the server waits 15 s for what a bot's game might bring, until it gives the character its extra storage back |
| `give` | who, item, [count] | an item through the game's own inventory |
| `use` | who, item, [at] | uses an item as from the hotbar, thrown ones towards `at` |
| `say` | who, text | types a chat line |
| `command` | who, line, [mod], [within_s] | runs a command of Kiln or a lab mod, without the `/`. With `mod` it waits until that mod wrote `DONE`, as `probe` does, and `as` keeps what the mod told: a line `LOOK {json}` is `name.LOOK`, the last of each kind |
| `move` | who, to | is put somewhere |
| `look` | who, at | looks at a place |
| `drive` | who, [x], [y], [jump], [sprint], [sneak], [glider] | movement keys held until the next `drive`; without fields all are let go |
| `inventory` | who | what the player carries |
| `position` | who | where the player stands, to come back to later: `{ near = "that name" }` |
| `arm` (agent) | who, item, [count] | the weapon is in the hand; arrows and spells go into their slot |
| `swing` (agent) | who, at, [times], [kind], [weapon] | strikes. Each blow ends with `swing.done`; with a bow wait for `hit.done` |
| `block` (agent) | who, [on], [at] | the guard goes up, or down |
| `spawn` | template, at, [yaw] | a creature or thing appears; it is never saved |
| `destroy` | what | what a `spawn` made goes away |
| `near` | at, radius, [component] | the things around a place, nearest first |
| `health` (agent) | what | `{ health, max }` |
| `chest` (agent) | what | what a chest holds |
| `save` (agent) | | the world is saved; ends when the file is written: `{ revision }` |
| `wait` | event or line, [count], within_s, [where] | goes on once it came |
| `probe` | mod, within_s, [times] | a lab mod works by itself and ends with the line `DONE`, or `FAILED` and why |
| `settle` (agent) | steps | the server makes this many steps |
| `pause` | seconds, why | nothing happens |
| `mark` | name | a mark in the events |
| `note` | values | works expressions out now and keeps them: `values = { before = "len(bag)" }` |
| `restart` | [end], [without], [config], [back_to], [new], [kiln], [over], [anyway] | the server ends (`"stop"` saves, `"kill"` does not) and starts again; `without`: mods left out this time, a name of `also`, or `"files"` for the scenario's own `files/`; `back_to = 1`: on the world that start 1 left; `new = true`: another server, with a new world; `kiln = "last"` or `"this"`: from now on with the last release, or with the Kiln that is judged. Its files change as an update changes them: settings, world, mods and Kiln's data stay. `over = true`: as somebody does it who unzips the server pack over the old one, so what only the old one had stays there. `anyway = true`: it goes on when the server crashed while it stopped, for a scenario that asks about that |

## What `expect` can say

Names (players, and what `as` named), numbers, texts, `true`, `false`, `none`, lists, `.field`, `[0]`, `== != < <= > >=`, `in`, `not in`,
`and`, `or`, `not`, `+ - * /` and these functions. It is a language of its own: no Python, no files, nothing else.

| Function | Meaning |
|---|---|
| `hits(target, [by])` | hits the server took for this target, all or those of one attacker |
| `damage(target, [by])` | the sum of their damage |
| `swings(who)` | blows this player made, whether they hit or not |
| `count(event, [where])` | events of this name: `count("hit.done", "damage > 20")` |
| `lines(mod, kind, [start])` | what a lab mod wrote as `KIND {json}`, as a list |
| `said(text, [start])` | lines of kiln.log with this text |
| `errors([start])` | Kiln's error lines |
| `warnings([start])` | Kiln's warnings |
| `row(name, [start])` | the state of a capability row: `"available"` or why not |
| `world([start])` | the world a start loaded: `{ id, revision }` |
| `saved([start])` | the revisions that were written |
| `item_count(slots, item)` | how many of an item are in what `inventory` or `chest` gave |
| `seen(value)` | whether the value was observed at all |
| `near(a, b, within)` | two numbers or places are at most this far apart |
| `first(list)` | its first entry |
| `last(list)` | its last entry |
| `len(x)` | how many entries |
| `sum(...)` | of numbers or a list of them |
| `min(...)` | the smallest |
| `max(...)` | the largest |
| `abs(x)` | without its sign |
| `round(x, [digits])` | rounded |

`start` is the number of a server start: 1, and one more after each `restart`. Without it: all starts, and for `row` and `world` the
newest one.

**Not seen is not false.** `hits(dummy) == 3` has no answer when nobody counted hits, and `lines("probe", "LAMP")[0]` has none when
the line never came. The same holds for `hits(A) == 0` when the agent was not in that start, for `len(lines("probe", "WRONG")) == 0` when the
probe wrote nothing at all, and for a start without a log. A fact without an answer makes the run UNSURE. It never makes it red, and never
green. A fact that cannot fail, as `hits(dummy) >= 0`, is a mistake that `check` finds.

## steps.py

For what the verbs and functions cannot say. A function with `lab` first is a verb of this scenario, one with `record` first a
function for `expect`:

```python
from lab import seen


def chase(lab, who, at):
    """The player follows the dog until it stands."""
    for _ in range(5):
        lab.do("move", who.name, to={"near": at, "by": [1, 0, 0]})
        lab.settle(30)
    return {"rounds": 5}


def lamp(record):
    """What the probe saw of the lamp, fact by fact."""
    look = seen.Facts()
    look.same("name", "Copper Lamp", seen.one(seen.records(record.log(1), "names-probe"), "LAMP")["name"])
    return look
```

`check` reads it without running it and finds sleeps, names that do not exist (verbs, events, items, what a bot can do), wrong arguments and
loops that never ask `lab` for anything. Everything that waits goes through
`lab` (`lab.wait`, `lab.probe`, `lab.settle`, `lab.until`, `lab.pause`), so that the server's pings are answered and its end is noticed. `lab.ends(mod)` tells
without waiting whether a probe is done, for a player who does something meanwhile (`gate-own-mods`).

A bot has no Kiln in its game. Where the player's own game matters, `lab.game_of(who, channel, version, heard)` stands in for it on one channel:
what the server sends to this player comes to `heard(game, msg, body)`, and `game.send(channel, msg, body)` is the player's (`gate-storage`).

## A lab mod

An ordinary mod with `kiln.mod.json`. A probe that works by itself logs `KIND {json}` lines, which `lines()` reads, and at its end
`DONE`, or `FAILED` and why it could not do its work. What is wrong in Kiln is not FAILED: log what you saw and let a fact judge it.

## What comes out

| Verdict | Exit | When |
|---|---|---|
| PASS | 0 | every fact and control holds, no step waited in vain, and the server stopped with code 0 when asked |
| FAIL | 1 | every control holds and a fact does not, or the server is gone; the last release does it right here; and the same again in a second run |
| UNSURE | 2 | a control does not hold, a fact was not seen, a step could not be done, red and then green, the facts hold but a step waited in vain or the server crashed while it stopped, or the server was gone and the last release gave no answer |
| INFRA | 3 | the machine, a part that is not what it was, events that were lost on the way, a fault of the lab runner; or the last release is red here in the same way |
| BROKEN | 4 | the scenario, its script or its lab mod is wrong |
| STOPPED | 5 | somebody stopped it |

A run keeps its evidence: the scenario, the logs of every start, all events, what `as` named. `judge` works on that alone, so a question
that was asked wrongly costs a second and not another server. It is removed after 30 days.

Only FAIL says that Kiln is broken. The result says so in a sentence, with the line of the fact and the code it is about.

### Kiln or the lab?

    python3 -I tools/pipe/lab run ID --runtime FOLDER --tools FOLDER --last FOLDER --last-tools FOLDER

`--last` is the last released Kiln as it is installed. When a lab is red, or its server is gone, that Kiln plays the same scenario on the same
machine, and the facts of both are compared:

| The last release | Verdict |
|---|---|
| does right what is wrong here, or its server lasts and ours is gone | FAIL: Kiln is broken |
| gets the same facts wrong, or its server is gone too | INFRA: another machine has to say. It may be this one, the lab, or a fault older than the release; it never becomes green by itself. When both servers are gone, the game without Kiln is started as well, and the message says whether that one lasts |
| gives no answer: a control does not hold there, a lab mod does not load in it | a wrong fact stays FAIL, a server that is gone stays UNSURE |

Without `--last` a wrong fact is FAIL and a server that is gone is UNSURE. What was wrong before Kiln came into it (a scenario with a mistake,
a port that is taken, a server killed from outside) asks nobody. The evidence of these starts is in `last/` and `bare/` beside the run's own.

## Parts

The game, Wine, a Wine prefix, Kiln as it is installed (`runtime`), built lab mods, the game's boot data, worlds, tools that no release
has, and files that an owner puts into the server's folder: each is a folder in the store with a name and the hash of every file. A lab gets links to them. They are looked at before each start
and after each stop; when a byte is not what it was, the part is dropped and the run is INFRA.

    python3 -I tools/pipe/lab part add game/1234567 FOLDER
    python3 -I tools/pipe/lab run ID --runtime FOLDER --tools FOLDER

**A fresh machine needs no hand.** `run` brings what is missing, and `python3 -I tools/pipe/lab ready` does it before anybody waits: the server
image's Wine from the address and SHA-512 in `docker/server/Dockerfile`, a prefix that this Wine makes, and the dedicated server, from the folder
that `--game-from` or `KILN_LAB_GAME` names or from Steam without an account (`steamcmd`, some 8 GB). When there are several game builds, a lab
takes the newest that this commit knows (`sigdb/builds/server`). A part that came like this is dropped when no run used it for 30 days.

A name stands for one content: adding other files under it is refused. The folder of `--runtime` is Kiln as it is unpacked, where no server
ever ran; it becomes a part under the hash of its files, and so does the one of `--tools`. `kiln-labbot.dll` in there has to come from the very
build of that Kiln: Kiln hooks nothing for the library of another build. Those are dropped when no run used them for 5 days.
The store and the runs must lie on one file system.

A lab runs under the Wine of Kiln's server image: the part `wine/<GE_PROTON_TAG of docker/server/Dockerfile>`, the archive's folder `files`, with
fsync. `KILN_LAB_WINE=9` or `--wine 9` takes `wine/9` instead, Ubuntu's Wine 9.0, for labs about that Wine; somebody has to add that part. A prefix belongs to the Wine that made
it: `part add prefix/NAME FOLDER --fact wine=<key of the Wine>`, and no other opens it. The result names the Wine (`parts`), whether fsync was on,
the server's steps a second and the machine's load (`health`).

A lab mod is built once for its sources and the Kiln it is compiled against, and its part holds only its own files. What Kiln's projects compile to is
kept beside the parts, so after a change in one mod only that mod is compiled.

## The gate of a release

Before a release goes out, its finished files have to pass the labs `labs/gate-*` on real servers (`gate = true`, and the name begins with `gate-`):

    tools/pipe/pipe run release-gate --input release=FOLDER

| Lab | It would have stopped |
|---|---|
| `gate-start` | a Kiln that does not come up without a mod, or lacks something that the last release had |
| `gate-stop` | a server that comes back with less, or more, than it saved last, and one that does not end when asked |
| `gate-old-save` | a world of the last release that does not open, or does not open there again |
| `gate-update` | files of the last release that stay behind and break the new one; settings that go |
| `gate-storage` | the extra storage that lost items on the way between two servers (0.2.0-dev.33.32) |
| `gate-weapon-hits` | hits that were lost beside mods that listen to them (0.2.0-dev.33.31) |
| `gate-loaders` | EML, ShroudForge and Enshwick mods that do not load any more, a ShroudForge mod with a mistake that takes the others or the server down, and a server with such mods that does not stop well |
| `gate-own-mods` | our published mods that do not load beside each other, and a villager that a mod asked for something and that stood still without a reason (0.2.0-dev.33.33) |

`gate-self-update` and its kind are no labs with a game in them but steps of the same target: the last released launcher and the last `kilnctl` update themselves and a server to the new
release ([docs/kiln/launcher/releasing.md](../docs/kiln/launcher/releasing.md)).

Each lab is a step of the engine ([pipeline/checks/gate.toml](../pipeline/checks/gate.toml)), and all of them run side by side. The two Kilns, this one and the
last released one ([last-release.toml](../pipeline/checks/last-release.toml)), are laid out from their release files and never from a build folder. The players' library
`kiln-labbot.dll` is in no release: the step `gate-labbot` builds it from the release's own source archive, with the stamp that its runtime names. It lies
beside the server's files only in the lab.

A step of `kind = "lab"` finds the parts in `$PIPE_PARTS` ([tools/pipe/README.md](../tools/pipe/README.md)), and `pipe lab run` leaves its evidence as
the step's output `lab/`. The engine makes the second try of a red step, so none is made here. Such a step has no packages of NuGet: `gate-lab-mods` brings them
and builds the lab mods of all gates, as parts under the hash of their sources. So both steps name the same sources.

On a server that gets its processor time late, one blow in a hundred passes its target. The release runs the labs before everything else on the machine
(`PIPE_FIRST=gate-lab`), and `gate-weapon-hits` says UNSURE when some blows of a weapon landed and some did not below 54 steps a second. All blows landed, or
none did: that says the same at any pace.

What no lab here sees: the player's own game with Kiln in it, a kill in the very middle of a write, and mods that are not public. For those, `pipe lab run gate-own-mods --also
own-mods=FOLDER` takes any folder with `kiln/mods/`.

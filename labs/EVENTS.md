# Lab events

What a server lab can wait for and count. A scenario names these events in `wait`, in a step's `until` and in the functions of
`expect` ([README.md](README.md)). `pipe lab check` reads the table below: an event that is not in it does not exist for a
scenario, unless its name begins with the id of one of the scenario's own mods (`part-moves.done`).

## How an event travels

The lab mod `lab-agent` appends each event as one line to `kiln/data/lab-agent/events.jsonl` in the server's folder, as soon as it
happens: one JSON object, UTF-8, a line feed at the end, written at once and flushed. The runner reads the file while the server
runs and keeps it with the result. A file and not a network message, because it is still there when the server crashes.

```json
{"event":"hit.done","step":18234,"utc":"2026-12-25T04:15:51.120Z","by":16,"target":5021,"damage":31.0,"health":169.0}
```

- `event`, `step` (the server step, counted by the game's own simulation) and `utc` (ISO 8601 with milliseconds) are in every line.
- Entities are numbers, as Kiln's API gives them. Where the entity was made by a lab helper, `target_serial` may stand beside it.
- The runner adds `start` (1 for the first server start of a scenario, 2 after a restart), `who` (the player's name in the
  scenario, from `bot`) and `n` (the event's number). It never changes what the agent wrote.
- The runner removes the file before each start, so the agent only appends.

Without `lab-agent` the runner makes the events marked "log" out of the lines that Kiln and the game write themselves. They then
have no `step`, and `settle` cannot be used. When both are there, the agent's count and the log's copy is dropped.

## The events

| Event | Fields | From | When |
|---|---|---|---|
| `server.started` | `pid` | runner | the server's process exists |
| `world.running` | | agent, log | the game runs its world: server steps are being made |
| `channel.open` | `channel`, `version` | agent, log | the control channel answers lab scripts |
| `mods.done` | `loaded`, `failed`, `skipped` | agent, log | every mod is loaded, or was refused |
| `registry.done` | | agent | the definitions of all mods are applied to the running world |
| `bot.spawned` | `bot`, `entity` | agent, runner | the bot's player stands in the world |
| `bot.intro_over` | `bot` | agent | the first-time spawn scene of a new character (17.7 s) is over: it can use items and fight |
| `bot.died` | `bot`, `by` | agent | the bot's health reached zero |
| `bot.left` | `bot`, `reason` | agent, runner | the bot is gone from the world |
| `swing.done` | `bot`, `weapon`, `blow` | agent | one blow of a bot is over, whether it hit or not |
| `hit.done` | `by`, `target`, `damage`, `health` | agent | the game's server took a hit: once for each blow and target. `health` is the target's, afterwards |
| `block.done` | `bot`, `by`, `damage` | agent | the bot blocked a blow |
| `world.saved` | `revision` | agent, log | the world file was written |
| `mark` | `name` | agent, runner | a scenario's own mark (`do = "mark"`) |
| `fault` | `mod`, `text` | agent, log | Kiln caught a fault. The runner counts them for every scenario |
| `server.ended` | `code` | runner | the server's process is gone |

`hit.done` must not depend on Kiln's own hit events: it is there to notice when those are lost. The agent reads it from what the
game changed (the target's health and its last hit), and says so in its own documentation.

## Questions the runner asks

Over the control channel `labbot:control` v1, the way `tools/labbot/labbot.py` does it: one JSON object with `op` and `seq`, one
answer with the same `seq`, `ok` and, when not ok, `error`. Everything `labbot-test` answers today stays as it is. New with
`lab-agent`:

| `op` | Fields | Answer |
|---|---|---|
| `clock` | | `step`, `utc`: now |
| `settle` | `steps` | `step`, after that many further server steps |
| `mark` | `name` | `step`; it also writes the event `mark` |
| `swing` | `id`, `target` or `at`, `times` | `started`: how many blows were begun. Each ends with `swing.done` |
| `block` | `id`, `on` | the guard is up, or down |
| `arm` | `id`, `item` | `slot`: the item is given, equipped and in the bot's hand |
| `health` | `entity` | `health`, `max` |
| `chest` | `entity` | `slots`, as `inventory` gives them |
| `save` | | `revision`, once the world file is written |

An unknown `op` is answered with `ok: false` and an `error` that contains `unknown op`. The runner then ends the lab as `BROKEN` and
names the operation: the scenario asks for something its mods cannot do.

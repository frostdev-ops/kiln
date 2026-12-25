# Interaction offers (C#)

An offer is the "E" prompt a player sees near an entity. `Kiln.Offers` (in `Kiln.Gameplay`) puts one on any
entity at run time and calls your handler when a player accepts it. It is the C# version of EMF's `offer`,
`offer_remove`, `spawn_offer` and `offer_active`.

Blocks (`world-blocks.md`, `interact`) give offers to your own props. Use `Offers` for anything else: a prop you
spawned, an existing world object without an offer, a creature.

## Example

```csharp
using Kiln;

var bell = await Offers.SpawnWithOffer("Prop_Deco_Steppeprops_Barrel_01", pos, "Ring the bell", 0, a =>
{
    Log.Info($"{a.Player} rang {a.Entity}");
});

Offers.Add(someEntity, null, OfferVerbs.Inspect, a => Log.Info($"{a.Player} looked"),
    new OfferOptions { RangeMeters = 4 });
// later: other words on the same entity, in one call
Offers.Replace(someEntity, "Look again", 0, a => Log.Info($"{a.Player} looked twice"));

if (Offers.IsActive(someEntity)) Offers.Remove(someEntity);
```

## API

All calls run on the tick thread, on a server.

| Call | What it does |
|---|---|
| `Offers.Add(entity, text, verb, handler, options?)` | Adds the offer. Throws `InvalidOperationException` with the reason when refused. |
| `Offers.TryAdd(entity, text, verb, handler, out reason, options?)` | The same, returns false and the reason. |
| `Offers.SpawnWithOffer(template, position, text, verb, handler, options?, spawn?)` | Spawns, then adds. |
| `Offers.Replace(entity, text, verb, handler, options?)` | Takes your offer off and puts this one on as soon as the game lets it (since 0.2.0-dev.33.31). Throws like `Add`. |
| `Offers.TryReplace(entity, text, verb, handler, out reason, options?)` | The same, returns false and the reason. |
| `Offers.Remove(entity)` | Takes your offer off. False if you have none there. |
| `Offers.IsActive(entity)` | You have an offer there (pending or active). |
| `Offers.Status(entity)` | `None`, `Pending`, `Active` or `Removing`. |
| `Offers.List()` | Every mod's offers (entity, owner, verb, accepts). |
| `Offers.Available` | False when no server world is running, or if offer component changes, interaction events or world positions are unavailable. |

- `text` sets the words shown for that offer. The server sends those words to compatible Kiln clients with content
  sync enabled. A joining client advertises support only when both prompt lookups are available.
  The entity has one shared label. Its ID is `Offers.CustomVerbId(text)`
  (the same ID EMF uses). Use `text: null` and a word from `OfferVerbs` for an authored game prompt.
- Custom text must be 1–63 UTF-8 bytes. Up to 128 distinct prompt texts can be active in a world, with a limit of
  4,096 distinct texts retained per process. Remove an offer before adding another text for the same entity.
  A stock game or content definition keeps precedence if it already defines that text ID.
- `OfferOptions`: `Sequence` (`OfferSequences.Touch` by default), `RangeMeters` (32 by default), `LowPriority`,
  `BuildMode`. `RangeMeters` is the prompt's range; see Rules for how far a press counts.
- The handler gets `OfferAccepted(Player, Entity)` and runs as your mod. An exception is logged in your log.

## Rules

- `Status` turns from `Pending` to `Active` a step or two after `Add`, whether or not a player is near. From then on
  the prompt is there for a player within `RangeMeters`, also when nobody moves.
- **A press is taken as far as the game holds the prompt lit**, not only within `RangeMeters` (since 0.2.0-dev.33.33).
  The game counts in whole metres: it lights the prompt once a player is within `RangeMeters` + 2 m and lets it go once
  every player is farther than `RangeMeters` + 6 m. Kiln takes a press up to that second number, so a lit prompt does
  not stand there doing nothing, and a creature that runs or a slow connection does not lose a press. A handler that
  wants the player closer checks the distance itself.
- The game shows a prompt only to a player within about 1.25 m of the entity's body (2.5 m in build mode), so `RangeMeters`
  never widens the game's own reach. It is measured to the entity's position: only on a body that reaches more than
  about `RangeMeters` + 3 m from that position can a player still see a prompt that the server declines. Give such a
  creature a larger `RangeMeters`. The game does not clear its "offered" mark when players leave, and the mark is the
  entity's, not a player's, so Kiln does not try to hide such a prompt.
- If the entity already had a `CheckPlayerInRange`, that distance decides from where the game offers it; `RangeMeters`
  still decides how far a press is taken. kiln.log says it once for a prompt, when that distance lights it farther out
  than the press reaches.
- `Replace` does not wait: `Status` says `Pending` until the new offer is on. A player who pressed E on the old one
  runs neither handler (the old one is on its way off, the new one is not for them). With the same words and options
  only the handler changes, at once. The same words with another option (a range, say) are another offer: the old one
  comes off. Where you have no offer it is `Add`; the last `Replace` wins; `Remove` drops a waiting one. If the game has
  meanwhile put an offer of its own there, `TryReplace` or a line in your log says that yours is not on.
- One offer per entity. Refused: players, entities with the game's own offer (chests, benches, beds), entities
  with another mod's offer, and a different offer from you on the same entity with `Add` (use `Replace`).
- Kiln adds `InteractionOfferRuntime`, `ClientInteractionOffer` and `CheckPlayerInRange`, and removes only the
  ones it added. If the game replaced the offer meanwhile, Kiln leaves it alone.
- When your mod unloads, Kiln removes its offers. Entities that go away drop their offers. When the server world
  closes, including a host returning to the menu, every offer and handler is dropped. Add offers again in the next world.
- At acceptance, the server checks the guest's distance to the target's current position: `RangeMeters` + 6 m, between
  whole metres. The game validates the current offer ID. A nearby player can keep a prompt active for the target; each
  guest must be in reach to accept it. A press from farther off is declined, and kiln.log says so once for a prompt (the
  distance, the reach, your mod).
- Needs kiln.gameplay with `component_change` and kiln.world (`Offers.Available`).

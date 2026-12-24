## Edit it from a data pack

The `fishing` registry holds three kinds of entries — select by trait so your edit reaches only the entries that have those
fields:

- `"has": ["catch"]` — the 18 catch templates (16 fish templates plus the boot and treasure containers). Live fields
  (`applies: "now"`): `wait.min`, `wait.max`, `biteAttempts.min`, `biteAttempts.max`, `fights`, `endurance`, `power`, `speed`,
  `outbreak.min`, `outbreak.max`, `qteWindow`, `advancedMinigame`, and `catchCountFactor`.
- `"has": ["fish"]` — only the 16 fish catch templates (`isFish: true`), excluding boots and treasure containers.
- `"has": ["spot"]` — the 30 fishing spot templates (`spotRadius`, `spawnTable`, live).
- `"has": ["table"]` — the 30 fishing spawn tables (`fish`, `shoes`, `canSpawnTrash`, `trashChance`, `applies: "restart"`).
  Table lists support `append`, `remove`, `replace` and `clear` at `GameStart`; Kiln keeps `fish` sorted by item id so bait
  weight boosts continue to match every fish entry.

Fishing rod and bait item tuning lives on the [items](items.md) registry (`fishingRod.shoeWeightFactor`,
`fishingRod.trashWeightFactor`, and `fishingBait.boosts`).

## Edit it from C#

```csharp
registry.Alter(stage =>
{
    foreach (var catchEntry in stage.Fishing.Select(has: ["fish"]))
    {
        catchEntry.CatchCountFactor = 3.0;          // 3 fish per catch, not for boots and treasure
        catchEntry.Wait.Min = catchEntry.Wait.Min * 0.5;
        catchEntry.Wait.Max = catchEntry.Wait.Max * 0.5;
        catchEntry.BiteAttempts.Max = 2;
    }

    foreach (var spot in stage.Fishing.Select(has: ["spot"]))
        spot.SpotRadius = 8.0;
});
```

For per-player rules or a cancelable catch callback, use [`Fishing`](../../services/fishing.md) (`Fishing.SetCatchFactor`
and `FishCaughtEvent`).

## Views

`RegistryViews.Find("fishing")` lists every catch template, fishing spot template and spawn table with its stable Kiln id
and `kind`.

## Worked example

3 fish per catch (excluding boots and treasure), half the bite wait, and a wider fishing spot radius:

```json
{
  "format": 1,
  "registry": {
    "alter": [
      { "registry": "fishing", "select": { "has": ["fish"] }, "field": "catchCountFactor", "op": 3 },
      { "registry": "fishing", "select": { "has": ["catch"] }, "field": "wait.min", "op": { "mul": 0.5 } },
      { "registry": "fishing", "select": { "has": ["catch"] }, "field": "wait.max", "op": { "mul": 0.5 } },
      { "registry": "fishing", "select": { "has": ["spot"] }, "field": "spotRadius", "op": 8 }
    ]
  }
}
```

To add a fish to the default spawn table at `GameStart`:

```json
{
  "format": 1,
  "registry": {
    "alter": [
      {
        "registry": "fishing",
        "select": "game:table__fishinglocation_generic_default",
        "field": "fish",
        "list": {
          "append": [
            { "item": "game:food_t6_raw_fish_fishfilet", "weight": 25, "timeOfDay": "allDay" }
          ]
        }
      }
    ]
  }
}
```

## In multiplayer

Every fishing roll, bite wait, minigame stat and catch handout runs on the authoritative server (`joinedClient: "serverOnly"`).
A data pack with only `fishing` edits needs no client mod (`"clients": "none"`), and 33.x or unmodified game clients work
against a 1.0 server with fishing edits without any wire-format change.

## Known limits

- Spawn table edits (`fish`, `shoes`, `canSpawnTrash`, `trashChance`) apply at `GameStart` (`applies: "restart"`). Live
  catch-template and spot edits apply on the next cast.
- `catchCountFactor` above 100 logs one warning per owner and runs as asked; very large catch counts can fill a player's
  inventory and trigger the game's inventory-full rollback.
- Adding brand-new fishing spot templates or spawn tables is not supported through `entry: "add"` yet.
- Not yet proven in a live game lab: in-game cast bite timing, spawn table roll after boot resize, and multi-fish
  handout through `catchCountFactor` on a live server.

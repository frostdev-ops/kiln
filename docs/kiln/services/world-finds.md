# Finding things in the shipped world (`WorldFinds`)

Since 1.0. One lookup over the game data on disk for placed objects, water, and terrain roofs / caves — without loading world areas and without stalling the server's tick thread.

| What | Where it works | Notes |
|---|---|---|
| Placed things (`InBox`, `Near`) | Server and client (positions from shipped data on disk) | Live state (`Loaded`, `Opened`, `Looted`, `Toggled`) is filled automatically when called on the server tick thread for loaded areas; on a client or off the tick thread it is `null`. |
| Shipped water (`WaterAt`, `InWater`, `WaterColumnsAt`, `ReadWaterMask`) | Server and client | 0.5 m grid, up to 6 vertical water layers per column; does not reflect player-placed water dispensers. |
| Shipped caves / terrain roofs (`RoofAt`, `UnderTerrainRoof`, `ReadCaveMask`) | Server and client | Baked solid terrain voxels (0.5 m to 32 m LOD chosen automatically); does not reflect player terraforming or building blocks. |

Evidence: [docs/re/world-status.md §13](../../re/world-status.md#13-shipped-world-finds-pearl-clams-fishing-spots-lore-notes-secret-doors-water-and-caves-server-27410843--client-27410447-kfc-1326332).

## Placed things

Reference `Kiln.Quests` (namespace `Kiln`). One lookup (`WorldFinds.InBox` / `WorldFinds.Near`) takes a `WorldFindKind` preset or any component/template selector:

```csharp
using Kiln;

await WorldFinds.WhenReady(); // indexed once off the game thread
var area = WorldBox.Around(playerPos, 300);

var clams = WorldFinds.InBox(area, WorldFindKind.PearlClams);
var spots = WorldFinds.InBox(area, WorldFindKind.FishingSpots);
var doors = WorldFinds.InBox(area, WorldFindKind.SecretDoors);
var braziers = WorldFinds.InBox(area, WorldFindKind.ByTemplate("*Brazier*"));

foreach (var found in clams)
    Log.Info($"{found.DisplayName} at {found.Position} (looted: {found.Looted})");
```

### Ready-made kinds and custom selectors

| Kind | Matches | Shipped world count |
|---|---|---:|
| `WorldFindKind.Chests` | Loot chests (`RandomLootContainer` + `InventoryEmptyState` with a scene loot id — same set as `WorldProgress.Chests`) | 3,364 |
| `WorldFindKind.PearlClams` | Pearl clams (`LootChest_Random_shell`, placed without a scene loot id) | 99 |
| `WorldFindKind.FishingSpots` | Placed fishing spots (`FishingSpot`) | 38 |
| `WorldFindKind.LoreNotes` | Placed lore notes and readable monuments (`LoreReading`) | 589 |
| `WorldFindKind.SecretDoors` | Interactive secret doors, shelves and hatches (`InteractionToggle` + `ServerToggleState` with `Secret` in template name; excludes fake shelves) | 257 |
| `WorldFindKind.ByComponent(name)` | Any template carrying the named ECS component (`"FishingSpot"`, `"LoreReading"`, `"keen::ecs::..."`) | Any |
| `WorldFindKind.ByTemplate(pattern)` | Any template matching a name or `*` / `?` wildcard pattern | Any |
| `WorldFindKind.ByTemplate(guid)` | One exact template by GUID | Any |
| `WorldFindKind.Any(...)` / `All(...)` | Combine kinds | Any |

### Threading and performance

The background index reads every template and scene chunk once per process off the game thread (shared with `WorldProgress`). Lookups (`WorldFinds.InBox`, `WorldFinds.Near`, `WorldProgress.Chest`, `WorldProgress.Chests`) **never read chunks on the calling (tick) thread**: if an area is requested before indexing completes, those chunks are prioritized for the background scan and answered from memory once ready (`WorldFinds.Pending(box)` reports whether any chunk in `box` is still waiting).

Every `WorldFind.DisplayName` is non-null and non-empty (localized from `LoreReading.entryName`, `LocaTagComponent`, `MapMarker`, or `BossHealthBar` when present, else derived cleanly from the template name). To refresh live state later on a previously cached `WorldFind`, call `WorldFinds.RefreshState(find)` on the server tick thread.

## Shipped water

Reads `WaterWorldResource`, `WaterChunkResource` and `WaterChunkData` directly from the archive on disk (182 non-empty chunks, ~8.3 MB total, lazily cached per chunk):

```csharp
if (WorldFinds.InWater(pos))
    Log.Info($"Water surface at {WorldFinds.WaterAt(pos)!.Value.SurfaceY:0.0} m");

// 2D water mask over a 1 km x 1 km box (north-to-south rows, NaN where dry)
var water = WorldFinds.ReadWaterMask(new WorldBox(2000, 2000, 3000, 3000), columns: 256, rows: 256);
if (water is not null && water.HasWater(col, row))
    Log.Info($"Surface {water.SurfaceY[row * water.Columns + col]:0.0} m");
```

## Shipped caves and terrain roofs

Reads baked `VoxelWorldResource` Solid tiles lazily into a bounded LRU cache (32 tiles) and automatically selects the LOD level matching the requested resolution (0.5 m through 32 m):

```csharp
if (WorldFinds.RoofAt(pos) is { UnderRoof: true } roof)
    Log.Info($"Under terrain roof at y={roof.RoofY:0.0} m ({roof.Headroom:0.0} m headroom)");

var caves = WorldFinds.ReadCaveMask(new WorldBox(2000, 2000, 3000, 3000), columns: 256, rows: 256);
if (caves is not null && caves.HasCave(col, row))
    Log.Info($"Cave roof at y={caves.RoofY[row * caves.Columns + col]:0.0} m");
```

Large grids (over 1,048,576 water cells or 262,144 cave cells) log one warning because decoding many tiles takes seconds — run them on a background task, not on the tick thread.

## Multiplayer and version compatibility

All reads use the local machine's shipped game archive (no network protocol changes). A 1.0 server or client works with 33.x peers unchanged; a client only reads shipped placements, water, and caves (never live server entity states for unloaded areas).

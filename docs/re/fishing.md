# Fishing: templates, spawn tables, bait/rod setups, read times and catch handout (server 27410843 / client 27410447)

Research for the `fishing` registry (id 679) and fish-per-catch rules/events (`kiln#331`).

Sources:
- **Server executable**: Steam build `27410843`, SHA-256 `8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427` (image base `0x140000000`).
- **Client executable**: Steam build `27410447`, SHA-256 `189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478` (image base `0x140000000`).
- **Game data**: KFC archive build `1326332` (4,386 `ItemInfo`, 12,454 `TemplateResource`, 30 `FishSpawnTableResource`, 7 `TrashLootTableResource`).

Tags: **[refl]** extracted from executable reflection, **[data]** decoded KFC archive, **[dis]** capstone disassembly of both executables.

## 1. Reflected types (identical on server 27410843 and client 27410447) **[refl]**

All 17 fishing reflection types match in size and layout hash across both builds:

| Type | Size | Layout hash | Key members |
|---|---:|---|---|
| `keen::ecs::Fishable` | 64 | `0xe05cb30e` | `+0x00 isFish` (bool), `+0x01 wantsAdvancedMinigame` (bool), `+0x02 fightsToPlay` (u8), `+0x04 endurance` (f32), `+0x08 power` (f32), `+0x0c speed` (f32), `+0x10 minOutbreakDuration` (Time), `+0x18 maxOutbreakDuration` (Time), `+0x20 quickTimeEventTimeFrame` (Time), `+0x28 minTimeUntilVisible` (Time), `+0x30 maxTimeUntilVisible` (Time), `+0x38 minBiteAttempts` (u8), `+0x39 maxBiteAttempts` (u8) |
| `keen::ecs::FishingSpot` | 20 | `0x686434f4` | `+0x00 spawnTable` (`FishSpawnTableReference`, 16 B GUID), `+0x10 radius` (f32) |
| `keen::ecs::Fishing` | 32 | `0x9143be69` | `+0x00 defaultSpawnTable` (`FishSpawnTableReference`), `+0x10 fallbackEntity` (`TemplateReference`) |
| `keen::fishing::FishSpawnTableResource` | 24 | `0x96779abd` | `+0x00 fishEntries` (`BlobArray<FishSpawnEntryResource>`), `+0x08 shoeEntries` (`BlobArray<ShoeSpawnEntryResource>`), `+0x10 canSpawnTrash` (bool), `+0x14 trashEntry` (`TrashSpawnEntryResource {percentage: f32}`) |
| `keen::fishing::FishSpawnEntryResource` | 12 | `0x438e8c00` | `+0x00 weight` (f32), `+0x04 timeFrame` (`FishSpawnTimeFrame`: `AllDay=0`, `Day=1`, `Night=2`), `+0x08 item` (`ItemId`, u32) |
| `keen::fishing::ShoeSpawnEntryResource` | 12 | `0x438e8c00` | `+0x00 percentage` (f32), `+0x04 timeFrame` (`FishSpawnTimeFrame`), `+0x08 item` (`ItemId`, u32) |
| `keen::fishing::TrashLootTableResource` | 8 | `0xd5317937` | `+0x00 entries` (`BlobArray<TrashLootEntryResource>`, 12 B `{weight: f32, timeFrame: enum, item: ItemId}`) |
| `keen::fishing::FishableItemSetup` | 20 | `0x5010cff4` | On `ItemInfo +0x7e4`: `+0x00 isSet` (bool), `+0x04 minigameEntity` (`TemplateReference`) |
| `keen::fishing::BaitItemSetup` | 28 | `0x3297df94` | On `ItemInfo +0x7f8`: `+0x00 isSet` (bool), `+0x04 trashLootTable` (`TrashLootTableResourceReference`), `+0x14 fishBooster` (`BlobArray<FishItemBooster>` 8 B `{item: ItemId +0, weightFactor: f32 +4}`) |
| `keen::fishing::FishingRodItemSetup` | 12 | `0xb1d0695e` | On `ItemInfo +0x814`: `+0x00 isSet` (bool), `+0x04 shoeWeightFactor` (f32), `+0x08 trashWeightFactor` (f32) |
| `keen::ecs::NetworkFishing` | 96 | `0xadd886b4` | `+0x00 state`, `+0x30 floatId`, `+0x34 fishId`, `+0x38 selectedFishable` (`ItemId`), `+0x3c fishableRarity` (`ItemRarity`), `+0x40 fishableLevel` (u32) |
| `keen::ecs::ServerFishing` | 248 | `0x45637027` | `+0x00 stateMachine` (`+0x00 state`, `+0x14 triggerFishingRodInstance`, `+0x28 triggerFishingBaitInstance`), `+0x50 minigameState`, `+0xa8 seed`, `+0xb0 wantedFloatPosition`, `+0xcc selectedSpawnTable` (16 B GUID) |

## 2. Shipped data census (KFC 1326332) **[data]**

- **18 catch templates** (`TemplateResource` holding `keen::ecs::Fishable`):
  - 15 fish (`Fish_T1_*` through `Fish_T7_*`, `isFish: true`), plus `Base_HookedFish` (`isFish: true`).
  - `TreasureContainer` (`isFish: false`) and `TreasureContainer_Shoe` (`isFish: false`).
- **30 fishing spot templates** (`TemplateResource` holding `keen::ecs::FishingSpot`, all `radius = 4.0`) in exact **1-to-1 bijection** with the **30 `FishSpawnTableResource`** resources.
  - `7ac6cdd5-f241-49ba-b0e5-d5310f8bed2d` is both `_FishingLocation_Generic_Default`'s `spawnTable` and `1_Player`'s `Fishing.defaultSpawnTable`.
  - 5 of the 30 spot templates are placed in the main world (38 placements total; see `docs/re/world-status.md` §13).
- **7 `TrashLootTableResource`** resources.
- **17 fishable items** (`ItemInfo.fishableItemSetup.isSet == true`): 15 fish items, `Food_T6_raw_fish_FishFilet` (`Base_HookedFish`), and `_Material_TX_Damaged_FurBoot_Fishing` (`TreasureContainer_Shoe`).
- **13 bait items** (`ItemInfo.baitItemSetup.isSet == true`) and **5 fishing rod items** (`ItemInfo.fishingRodItemSetup.isSet == true`).

## 3. Server authority and read times **[dis]**

Client programs (`client_player_fishing`, `client_fishing_fish`, `client_fishing_float`) never declare or read `Fishable`, `FishingSpot`, `FishSpawnTableResource`, `TrashLootTableResource`, or `ItemRegistry`; they replicate only `NetworkFishing`, `NetworkFishingFish`, and `NetworkFishingFloat`. All fishing gameplay values are therefore server-authoritative (`joinedClient: "serverOnly"`).

1. **Catch templates (`keen::ecs::Fishable`) — read `now` (per cast)**:
   - `server_player_fishing` (server `0x15d730`, client `0x3a3a90`) dispatches through its state switch (`server 0x15ebb0`, `client 0x3a53d0`).
   - State 16 (`WaitForFish`, server `0x1578d0`, client `0x39b840`) reads every `Fishable` field (`wantsAdvancedMinigame`, `fightsToPlay`, `endurance`, `power`, `speed`, `min/maxOutbreakDuration`, `quickTimeEventTimeFrame`, `min/maxTimeUntilVisible`, `min/maxBiteAttempts`) directly from the live `Fishable` template pointer (`rbp`) when spawning a fish on each cast. Live edits via `KILN_GD_TEMPLATES` take effect on the next cast.
2. **Fishing spots (`keen::ecs::FishingSpot`) — read `now` (per cast)**:
   - When the float lands, the server scans `FishingSpot` entities using their template's `radius` and `spawnTable` GUID, storing the chosen GUID in `ServerFishing.selectedSpawnTable` (`+0xcc`). Live edits to `FishingSpot.radius` via `KILN_GD_TEMPLATES` take effect on the next cast.
3. **Spawn tables (`keen::fishing::FishSpawnTableResource`) and baits/rods — read per cast**:
   - State 13 (`ReadSpawnTable`, server `0x156120`, client `0x39a090`) acquires `FishSpawnTableResource` (and `bait->trashLootTable` when set) via `ResourceSystem` (`0x14cb30` / `0x390680`) and releases it immediately after rolling in `SpawnTableRoll` (`server 0x1599d0`).
   - Because `FishSpawnTableResource` is not a resident `kiln.gamedata` section, the `fishing` registry edits it through the boot back-end (`applies: "restart"`, `backend: "boot"`, with `"resize": true` on `fishEntries` and `shoeEntries`).
   - **Sort invariant in `SpawnTableRoll` (`server 0x159ae0..0x159bec`)**: `SpawnTableRoll` walks `fishEntries` (`rsi`) and `bait->baitItemSetup.fishBooster` (`r8`, index `rbx`, initialized to 0 once before the loop) in a single two-pointer merge (`0x159bc0: cmp edx, [r8+rbx*8]; je boost; jb break`). **Both `fishEntries` and `baitItemSetup.fishBooster` must be sorted by `item` (`uint32_t ItemId` ascending)** or bait boosts fail to match entries out of order.
   - `SpawnTableRoll` reads `ItemInfo.fishingRodItemSetup.shoeWeightFactor` (`+0x818`, `0x159c85`) and `trashWeightFactor` (`+0x81c`) directly from the live `ItemRegistry` entry on every cast (`read: "now"`, `backend: "live"`).
   - `timeFrame` (`+0x04`): `0` = `AllDay`, `1` = `Day` (`IsDay` `0x95b920` must return true), `2` = `Night` (`IsDay` must return false). Outside its time frame an entry's weight is zeroed (`0x159b80`).

## 4. Catch handout site (`WaitForLootFish`, state 37) **[dis]**

State 37 (`WaitForLootFish`) is invoked from the state switch (`server 0x15f718`, `client 0x3a5f38`):
- **Server `27410843`**: `0x158150` (`void WaitForLootFish(StateCtx* rcx, uint8_t phase dl)`).
- **Client `27410447`**: `0x39c0c0` (byte-for-byte identical instructions modulo relative call/RIP targets).

On update (`dl == 0`), after verifying `ServerFishing->state == 0x25` (`[rbx+0x130]`) and non-zero `NetworkFishing->selectedFishable` (`[rbx+0xa0]+0x38`, loaded into `edi`):
1. Builds an `InventoryTransaction` at `[rbp+0x60]` with `ItemRegistry` (`[rbx+0x1d8]`) and player entity ID (via `CurrentEntityId`).
2. Copies `NetworkFishing->fishableRarity` (`+0x3c`) and `NetworkFishing->fishableLevel` (`+0x40`).
3. At `server 0x158341` / `client 0x39c2b1`:
   - `mov dword ptr [rsp + 0x28], 1` — hardcoded catch count = `1`.
   - `mov dword ptr [rsp + 0x20], edi` — `ItemId` (`selectedFishable`).
   - `server 0x15834d` / `client 0x39c2bd`: `call InventoryTransaction::AddItem` (`server 0x1b51e0`, `client 0x4178a0`).
4. At `server 0x158352` / `client 0x39c2c2`:
   - Checks `byte [rsp + 0x58] == 0` (no error) and `dword [rsp + 0x60] == 0` (zero remainder).
   - On success: calls `Commit` (`server 0x1b2ae0`, `client 0x415270`) and sets `*transition = 1` (`byte [[rsi+0x38]] = 1`, finishing the catch).
   - On failure (e.g. inventory full): calls `Rollback` (`server 0x1bb590`, `client 0x41d590`) and sets `*transition = 2`.
   - If `*transition` stays `0`, the state machine remains in state 37 and retries `WaitForLootFish` on the next tick.

### Hook context at `server 0x15834d` / `client 0x39c2bd`
At the `call AddItem` instruction:
- `r8d` = player `EntityId`
- `edi` and `[rsp + 0x20]` = caught `ItemId` (`selectedFishable`)
- `[rsp + 0x28]` = `uint32_t` count (`1`, writable before calling `AddItem`)
- `rsi` = `StateCtx*`:
  - `[rsi + 0x08]` = `FishingIter*` (contains `NetworkFishing*` at `+0xa0`, `ServerFishing*` at `+0x130` with `selectedSpawnTable` GUID at `+0xcc`, and `ItemRegistry*` at `+0x1d8`)
  - `[rsi + 0x38]` = `uint8_t* transition` (leave `0` to hold one tick while `FishCaughtEvent` runs on the tick thread; skip `AddItem` with `[rsp+0x58]=0, [rsp+0x60]=0` to commit an empty transaction with `transition = 1` when canceled or `count == 0`).

### 33.x <-> 1.0 compatibility
Because fishing rolls, bite waits, spawn tables, and `AddItem` run exclusively on the authoritative server world, a 1.0 server with fishing edits works with 33.x and vanilla clients without any wire-format change (clients receive the resulting `NetworkFishing` state and inventory updates normally). Conversely, a 1.0 client joining a 33.x server simply runs whatever fishing rules that server runs; client-only singleplayer/co-op hosting applies the host's own fishing edits locally.

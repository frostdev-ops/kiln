// SPDX-License-Identifier: MIT
// Unit tests for unified WorldFinds (placed things, pearl clams, fishing spots, lore notes, secret doors, arbitrary
// templates/components, zero tick-thread reads), ShippedWater (all 5 encoding modes + multi-layer + area mask), and
// ShippedCaves (baked voxel tile codec, roof detection, cave area mask & LOD choice). No game process required.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using Xunit;

namespace Kiln.QuestTests;

[Collection("Flame service")]
public sealed class WorldFindsTests : IDisposable
{
    public void Dispose()
    {
        WorldIndex.Reset();
        ShippedWaterRuntime.Reset();
        ShippedCavesRuntime.Reset();
    }

    // ---- Placed things: unified lookup, presets, custom selectors, non-blocking index ----

    internal sealed class FakeFindsWorld : IWorldData
    {
        public const int Width = 4, Global = Width * Width;
        public readonly Guid Chest = Guid.NewGuid();
        public readonly Guid PearlClam = Guid.NewGuid();
        public readonly Guid FishingSpot = Guid.NewGuid();
        public readonly Guid LoreNote = Guid.NewGuid();
        public readonly Guid SecretDoor = Guid.NewGuid();
        public readonly Guid FakeSecretShelf = Guid.NewGuid();
        public readonly Guid CustomProp = Guid.NewGuid();
        public readonly Guid GlobalMarker = Guid.NewGuid();

        public readonly ConcurrentQueue<(int Part, int Thread)> Reads = new();
        public ManualResetEventSlim? Hold;   // the placed index's reads wait for it
        public int ReadsOnThisThread => Reads.Count(r => r.Thread == Environment.CurrentManagedThreadId);

        public string Route => "fake-finds";
        public List<QueryRecord> Queries() => [];
        public WorldIndex.SceneInfo? Scene() => new(Guid.Empty, Width, Global, "fake");

        public IEnumerable<Guid> Templates() =>
            [Chest, PearlClam, FishingSpot, LoreNote, SecretDoor, FakeSecretShelf, CustomProp, GlobalMarker];

        public TemplateData? Template(Guid g)
        {
            if (g == Chest)
                return new(g, "LootChest_Random_Gold", [Fnv.Component("RandomLootContainer"), Fnv.Component("InventoryEmptyState")], [], 0, 0, null, false);
            if (g == PearlClam)
                return new(g, "LootChest_Random_shell", [Fnv.Component("RandomLootContainer"), Fnv.Component("InventoryEmptyState")], [], 0, 0, null, false);
            if (g == FishingSpot)
                return new(g, "_FishingLocation_Generic_MoreFish", [Fnv.Component("FishingSpot")], [], 0, 0, null, false);
            if (g == LoreNote)
                return new(g, "LoreText_Springlands_01", [Fnv.Component("LoreReading")], [], 0, 0, null, false) { LoreTag = 0x12345678u };
            if (g == SecretDoor)
                return new(g, "Door_Secret_Stone01", [Fnv.Component("InteractionToggle"), Fnv.Component("ServerToggleState")], [], 0, 0, null, false);
            if (g == FakeSecretShelf)
                return new(g, "Base_Shelf_Secret_01_Fake", [Fnv.Component("ModelComponent")], [], 0, 0, null, false);
            if (g == CustomProp)
                return new(g, "Prop_Ancient_Brazier", [Fnv.Component("LightSource")], [], 0, 0, null, false);
            if (g == GlobalMarker)
                return new(g, "MapMarker_Custom_Beacon", [Fnv.Component("MapMarker")], [], 0, 0xabcdef01u, null, false);
            return null;
        }

        public (Guid[] Templates, List<ScenePlacement> Placements) Chunk(WorldIndex.SceneInfo scene, int part, bool all, Func<Guid, bool>? want, bool withLoot)
        {
            Reads.Enqueue((part, Environment.CurrentManagedThreadId));
            if (withLoot && all) Hold?.Wait(TimeSpan.FromSeconds(30));
            if (part == 0)
            {
                return (
                    [Chest, PearlClam, FishingSpot, LoreNote, SecretDoor, FakeSecretShelf, CustomProp],
                    [
                        new(part, 0, Chest, new(50, 10, 50), [], null, 0x1001u),
                        new(part, 1, PearlClam, new(60, 5, 55), [], null, 0u),          // LootId == 0!
                        new(part, 2, FishingSpot, new(70, 2, 60), [], null, 0x2001u),
                        new(part, 3, LoreNote, new(80, 12, 65), [], null, 0u),
                        new(part, 4, SecretDoor, new(90, 15, 70), [], null, 0u),
                        new(part, 5, FakeSecretShelf, new(92, 15, 70), [], null, 0u),  // fake shelf: no InteractionToggle/ServerToggleState
                        new(part, 6, CustomProp, new(110, 20, 80), [], null, 0u),
                    ]);
            }
            if (part == 5) // chunk (1, 1) -> [256..512, 256..512]
            {
                return (
                    [PearlClam, SecretDoor],
                    [
                        new(part, 0, PearlClam, new(300, 4, 310), [], null, 0u),
                        new(part, 1, SecretDoor, new(320, 8, 330), [], null, 0u),
                    ]);
            }
            if (part == Global)
            {
                return ([GlobalMarker], [new(part, 0, GlobalMarker, new(150, 100, 150), [], null, 0u)]);
            }
            return ([], []);
        }
    }

    internal static FakeFindsWorld SetupFindsWorld()
    {
        WorldIndex.Reset();
        var fake = new FakeFindsWorld();
        WorldIndex.Source = new MemoryResources();
        WorldIndex.Data = fake;
        Assert.True(WorldIndex.Wait(bosses: true, TimeSpan.FromSeconds(30)));
        return fake;
    }

    [Fact]
    public void Nothing_is_indexed_until_a_mod_asks()
    {
        var fake = SetupFindsWorld();
        var before = fake.Reads.Count;

        // the released chest lookups work from the released index and keep no list of placements
        Assert.NotEmpty(WorldIndex.ChestsNear(new(55, 10, 52), 50));
        Assert.Equal(WorldIndexState.NotStarted, PlacedIndex.Current.State);
        Assert.Empty(PlacedIndex.Current.Chunks);

        var box = new WorldBox(0, 0, 200, 200);
        _ = WorldFinds.InBox(box, WorldFindKind.FishingSpots);   // asks: the index starts
        Assert.True(SpinWait.SpinUntil(() => !WorldFinds.Pending(box), TimeSpan.FromSeconds(30)));
        Assert.Single(WorldFinds.InBox(box, WorldFindKind.FishingSpots));
        Assert.True(WorldFinds.WhenReady(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult());
        Assert.True(WorldFinds.Ready);
        Assert.Equal(WorldIndexState.Ready, WorldFinds.State);
        Assert.False(WorldFinds.Pending(new WorldBox(0, 0, 1024, 1024)));
        Assert.True(fake.Reads.Count > before);
        Assert.Equal(0, fake.ReadsOnThisThread);

        // every chunk once: the 16 regular ones and the global one
        Assert.Equal(FakeFindsWorld.Global + 1, PlacedIndex.Current.Chunks.Count);
    }

    [Fact]
    public void Unified_lookup_finds_all_five_presets_custom_components_and_templates_without_blocking_calling_thread()
    {
        var fake = SetupFindsWorld();
        var all = new WorldBox(0, 0, 1024, 1024);
        Assert.True(WorldFinds.WhenReady(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult());

        // Chests vs PearlClams: Chests only returns LootId != 0 (preserving WorldProgress.Chests), PearlClams returns LootId == 0
        var chests = WorldFinds.InBox(all, WorldFindKind.Chests);
        var clams = WorldFinds.InBox(all, WorldFindKind.PearlClams);
        var fishing = WorldFinds.InBox(all, WorldFindKind.FishingSpots);
        var lore = WorldFinds.InBox(all, WorldFindKind.LoreNotes);
        var doors = WorldFinds.InBox(all, WorldFindKind.SecretDoors);

        Assert.Equal("LootChest_Random_Gold", Assert.Single(chests).Template);
        Assert.Equal(0x1001u, chests[0].LootId);
        Assert.Equal(2, clams.Count);
        Assert.All(clams, c => Assert.Equal("LootChest_Random_shell", c.Template));
        Assert.All(clams, c => Assert.Equal(0u, c.LootId));

        // Existing WorldProgress chest list still returns only the real chest, never pearl clams
        Assert.Equal(0x1001u, Assert.Single(WorldIndex.ChestsNear(new(55, 10, 52), 50)).P.LootId);

        Assert.Equal("_FishingLocation_Generic_MoreFish", Assert.Single(fishing).Template);
        Assert.Equal("LoreText_Springlands_01", Assert.Single(lore).Template);
        Assert.Equal(0x12345678u, lore[0].NameTag);

        // SecretDoors excludes Base_Shelf_Secret_01_Fake (no InteractionToggle / ServerToggleState)
        Assert.Equal(2, doors.Count);
        Assert.All(doors, d => Assert.Equal("Door_Secret_Stone01", d.Template));

        // Custom component, exact/wildcard template name, GUID, global chunk, and combinators
        Assert.Equal("Prop_Ancient_Brazier", Assert.Single(WorldFinds.InBox(all, WorldFindKind.ByComponent("lightSource"))).Template);
        Assert.Equal("Prop_Ancient_Brazier", Assert.Single(WorldFinds.InBox(all, WorldFindKind.ByComponent("keen::ecs::LightSource"))).Template);
        Assert.Equal(3, WorldFinds.InBox(all, WorldFindKind.ByTemplate("*secret*")).Count);
        Assert.Equal(2, WorldFinds.InBox(all, WorldFindKind.ByTemplate(fake.PearlClam)).Count);
        Assert.Equal("MapMarker_Custom_Beacon", Assert.Single(WorldFinds.InBox(all, WorldFindKind.ByComponent("MapMarker"))).Template);
        Assert.Equal(3, WorldFinds.InBox(all, WorldFindKind.Any(WorldFindKind.Chests, WorldFindKind.PearlClams)).Count);

        // Vertical Y filter on WorldBox
        Assert.Empty(WorldFinds.InBox(new WorldBox(0, 0, 200, 200, MinY: 50, MaxY: 60), WorldFindKind.Chests));
        Assert.Single(WorldFinds.InBox(new WorldBox(0, 0, 200, 200, MinY: 5, MaxY: 15), WorldFindKind.Chests));

        // Near sorts nearest first
        var near = WorldFinds.Near(new(60, 5, 55), 500, WorldFindKind.PearlClams);
        Assert.Equal(2, near.Count);
        Assert.Equal(new WorldPosition(60, 5, 55), near[0].Position);
        Assert.Equal(new WorldPosition(300, 4, 310), near[1].Position);

        // DisplayName rule: never null or empty on any result
        foreach (var item in chests.Concat(clams).Concat(fishing).Concat(lore).Concat(doors))
        {
            Assert.False(string.IsNullOrWhiteSpace(item.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(item.DisplayNameIn("en-us")));
        }

        // Zero reads on the calling thread
        Assert.Equal(0, fake.ReadsOnThisThread);
    }

    // ---- What is kept goes with the mods that asked ----

    private static T As<T>(ModContext mod, Func<T> body)
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return body(); }
        finally { ModContext.CurrentMod = outer; }
    }

    private static ModContext NewMod(string id, ulong owner) =>
        new(new ModInfo(id, id, "1.0.0", ""), new Logger(owner), "") { Owner = owner };

    private static readonly WorldBox Everything = new(0, 0, 1024, 1024);

    [Fact]
    public void What_is_kept_is_freed_when_the_last_mod_that_asked_unloads()
    {
        SetupFindsWorld();
        var terrain = SimpleTerrain();
        ModContext a = NewMod("finds-a", 301), b = NewMod("finds-b", 302), c = NewMod("finds-c", 303);

        As(a, () => WorldFinds.InBox(Everything, WorldFindKind.PearlClams));
        Assert.True(As(a, () => WorldFinds.WhenReady(TimeSpan.FromSeconds(30))).GetAwaiter().GetResult());
        Assert.Equal(2, As(b, () => WorldFinds.InBox(Everything, WorldFindKind.PearlClams)).Count);
        Assert.NotNull(As(a, () => WorldFinds.RoofAt(new(3.5, 10.5, 3.5))));
        Assert.NotNull(As(b, () => WorldFinds.RoofAt(new(3.5, 10.5, 3.5))));
        Assert.Equal(1, terrain.ResourceReads);

        a.Retire();   // one that asked is still there: it keeps its answers, nothing is read again
        Assert.Equal(WorldIndexState.Ready, PlacedIndex.Current.State);
        Assert.Equal(2, As(b, () => WorldFinds.InBox(Everything, WorldFindKind.PearlClams)).Count);
        Assert.NotNull(As(b, () => WorldFinds.RoofAt(new(3.5, 10.5, 3.5))));
        Assert.Equal(1, terrain.ResourceReads);

        b.Retire();
        Assert.Equal(WorldIndexState.NotStarted, PlacedIndex.Current.State);
        Assert.Empty(PlacedIndex.Current.Chunks);
        Assert.Equal(1, terrain.ResourceReads);

        // the next one builds it anew
        Assert.True(As(c, () => WorldFinds.WhenReady(TimeSpan.FromSeconds(30))).GetAwaiter().GetResult());
        Assert.Equal(2, As(c, () => WorldFinds.InBox(Everything, WorldFindKind.PearlClams)).Count);
        Assert.NotNull(As(c, () => WorldFinds.RoofAt(new(3.5, 10.5, 3.5))));
        Assert.Equal(2, terrain.ResourceReads);
        c.Retire();
    }

    [Fact]
    public void Unloading_while_the_index_is_built_ends_the_wait_at_once_and_leaves_nothing()
    {
        var fake = SetupFindsWorld();
        using var hold = new ManualResetEventSlim();
        fake.Hold = hold;
        var a = NewMod("finds-early", 304);
        As(a, () => WorldFinds.InBox(Everything, WorldFindKind.PearlClams));
        var ready = As(a, () => WorldFinds.WhenReady(TimeSpan.FromSeconds(20)));
        var before = fake.Reads.Count;
        Assert.True(SpinWait.SpinUntil(() => fake.Reads.Count > before - 1 && PlacedIndex.Current.State == WorldIndexState.Building, TimeSpan.FromSeconds(10)));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        a.Retire();   // the tick thread: it must not wait for the read that is under way
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"the unload took {clock.Elapsed}");
        Assert.False(ready.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
        Assert.Equal(WorldIndexState.NotStarted, PlacedIndex.Current.State);

        // the old thread ends and leaves nothing in the index of the mod that asks next
        var b = NewMod("finds-next", 305);
        As(b, () => WorldFinds.InBox(Everything, WorldFindKind.PearlClams));
        hold.Set();
        Assert.True(As(b, () => WorldFinds.WhenReady(TimeSpan.FromSeconds(30))).GetAwaiter().GetResult());
        Assert.Equal(FakeFindsWorld.Global + 1, PlacedIndex.Current.Chunks.Count);
        Assert.Equal(2, As(b, () => WorldFinds.InBox(Everything, WorldFindKind.PearlClams)).Count);
        b.Retire();
        Assert.Empty(PlacedIndex.Current.Chunks);
    }

    [Fact]
    public void A_gone_mods_late_calls_answer_with_nothing_and_start_nothing()
    {
        SetupFindsWorld();
        var terrain = SimpleTerrain();
        var mod = NewMod("finds-late", 306);
        var find = new WorldFind(new(1, 2, 3), "x", Guid.NewGuid(), 0, 0, EntityId.None, null, null, null);
        var at = new WorldPosition(3.5, 10.5, 3.5);
        (string Name, Func<object?> Call, object? Nothing)[] calls =
        [
            ("Ready", () => WorldFinds.Ready, false),
            ("State", () => WorldFinds.State, WorldIndexState.NotStarted),
            ("WhenReady", () => WorldFinds.WhenReady(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult(), false),
            ("Pending", () => WorldFinds.Pending(Everything), false),
            ("InBox", () => WorldFinds.InBox(Everything, WorldFindKind.Chests).Count, 0),
            ("Near", () => WorldFinds.Near(at, 500, WorldFindKind.Chests).Count, 0),
            ("RefreshState", () => WorldFinds.RefreshState(find), find),
            ("TerrainAvailable", () => WorldFinds.TerrainAvailable, false),
            ("RoofAt", () => WorldFinds.RoofAt(at), null),
            ("UnderTerrainRoof", () => WorldFinds.UnderTerrainRoof(at), false),
            ("ReadCaveMask", () => WorldFinds.ReadCaveMask(new(0, 0, 16, 16), 4, 4), null),
            ("WaterAvailable", () => WorldFinds.WaterAvailable, false),
            ("WaterAt", () => WorldFinds.WaterAt(at), null),
            ("InWater", () => WorldFinds.InWater(at), false),
            ("WaterColumnsAt", () => WorldFinds.WaterColumnsAt(3, 3).Count, 0),
            ("ReadWaterMask", () => WorldFinds.ReadWaterMask(new(0, 0, 16, 16), 4, 4), null),
        ];
        foreach (var (name, call, nothing) in calls)
            Kiln.TestKit.LateCalls.LateCall(mod, () => Assert.True(Equals(nothing, call()), $"{name} answered a gone mod"),
                () => (PlacedIndex.Current.State, PlacedIndex.Current.Chunks.Count, terrain.ResourceReads));
    }

    // ---- Shipped Water: modes 0, 1, 2, 3, 4 + multi-layer + area mask ----

    private static byte[] BuildWaterChunkBlob(uint[] offsets, ushort[] waterData)
    {
        // Header 40 B: 5 BlobArrays (waterChunkOffsets @0, displacing @8, waterData @16, displacingData @24, surfaceMasks @32)
        var offAt = 40;
        var wdAt = offAt + offsets.Length * 4;
        var buf = new byte[wdAt + waterData.Length * 2];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), offAt - 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)offsets.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), wdAt - 16);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), (uint)waterData.Length);
        for (var i = 0; i < offsets.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offAt + i * 4, 4), offsets[i]);
        for (var i = 0; i < waterData.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(wdAt + i * 2, 2), waterData[i]);
        return buf;
    }

    private static byte[] BuildWaterChunkResource(byte[] blobHash16, ulong[] mask16, bool containsWater = true)
    {
        var buf = new byte[48 + 16 * 8];
        blobHash16.CopyTo(buf, 0);
        buf[32] = containsWater ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(36, 4), 48 - 36);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40, 4), 16u);
        for (var i = 0; i < 16; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(48 + i * 8, 8), mask16[i]);
        return buf;
    }

    private sealed class FakeWaterSource(byte[] worldBytes, Dictionary<uint, byte[]> chunks, Dictionary<string, byte[]> blobs) : ShippedWaterRuntime.ISource
    {
        private readonly Guid _guid = Guid.NewGuid();
        public bool Available => true;
        public AssetKey[] List(uint type)
        {
            if (type == ShippedWaterRuntime.WaterWorldType) return [new(_guid, type, 0)];
            if (type == ShippedWaterRuntime.WaterChunkType) return [.. chunks.Keys.Select(p => new AssetKey(_guid, type, p))];
            return [];
        }
        public byte[]? ReadResource(AssetKey key)
        {
            if (key.Type == ShippedWaterRuntime.WaterWorldType) return worldBytes;
            if (key.Type == ShippedWaterRuntime.WaterChunkType) return chunks.GetValueOrDefault(key.Part);
            return null;
        }
        public byte[]? ReadBlob(byte[] hash16) => blobs.GetValueOrDefault(Convert.ToHexString(hash16));
    }

    [Fact]
    public void Shipped_water_decodes_all_five_modes_multi_layer_spans_and_area_masks()
    {
        // Build a 1x1 chunk world (256m x 256m) with 5 non-empty sub-tiles using modes 0, 1, 2, 3, 4:
        // sub-tile 0 (tx=0,tz=0, x in [0,8), z in [0,8)): mode 0 (1x1), 2 vertical spans: bottom=20 (10m) depth=512 (1m); bottom=40 (20m) depth=256 (0.5m)
        // sub-tile 1 (tx=1,tz=0, x in [8,16), z in [0,8)): mode 1 (2x2), only cell (gx=1, gz=0) -> idx 1 has bottom=30 (15m) depth=1024 (2m)
        // sub-tile 2 (tx=2,tz=0, x in [16,24), z in [0,8)): mode 2 (4x4), cell (gx=2, gz=1) -> idx 6 has bottom=10 (5m) depth=512 (1m)
        // sub-tile 3 (tx=3,tz=0, x in [24,32), z in [0,8)): mode 3 (8x8 + 4 u16 mask), cell (gx=5, gz=2) -> idx 21 has bottom=100 (50m) depth=768 (1.5m)
        // sub-tile 32 (tx=0,tz=1, x in [0,8), z in [8,16)): mode 4 (16x16 + 16 u16 mask), cell (lx=3, lz=7) -> idx 115 has bottom=200 (100m) depth=256 (0.5m)
        var wd = new List<ushort>();
        var offsets = new List<uint>();

        // sub 0: mode 0
        offsets.Add((uint)wd.Count);
        wd.AddRange([0, 2, 20, 512, 40, 256]);

        // sub 1: mode 1 (4 cells: 0, 1, 2, 3)
        offsets.Add((uint)wd.Count);
        wd.AddRange([1, 0, 1, 30, 1024, 0, 0]);

        // sub 2: mode 2 (16 cells, only idx 6 populated)
        offsets.Add((uint)wd.Count);
        wd.Add(2);
        for (var i = 0; i < 16; i++)
        {
            if (i == 6) wd.AddRange([1, 10, 512]);
            else wd.Add(0);
        }

        // sub 3: mode 3 (4 u16 mask, bit 21 -> word 1 bit 5)
        offsets.Add((uint)wd.Count);
        wd.AddRange([3, 0, (ushort)(1 << 5), 0, 0, 1, 100, 768]);

        // sub 32: mode 4 (16 u16 mask, bit 115 -> word 7 bit 3)
        offsets.Add((uint)wd.Count);
        wd.Add(4);
        for (var w = 0; w < 16; w++) wd.Add(w == 7 ? (ushort)(1 << 3) : (ushort)0);
        wd.AddRange([1, 200, 256]);

        var blob = BuildWaterChunkBlob([.. offsets], [.. wd]);
        var hash = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var mask = new ulong[16];
        mask[0] = (1UL << 0) | (1UL << 1) | (1UL << 2) | (1UL << 3) | (1UL << 32);

        var worldBytes = new byte[276];
        BinaryPrimitives.WriteUInt32LittleEndian(worldBytes.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(worldBytes.AsSpan(4, 4), 1);

        ShippedWaterRuntime.Reset();
        ShippedWaterRuntime.Source = new FakeWaterSource(
            worldBytes,
            new Dictionary<uint, byte[]> { [0] = BuildWaterChunkResource(hash, mask) },
            new Dictionary<string, byte[]> { [Convert.ToHexString(hash)] = blob });

        Assert.True(WorldFinds.WaterAvailable);

        // Mode 0: two vertical layers
        var cols0 = WorldFinds.WaterColumnsAt(2.2, 2.2);
        Assert.Equal(2, cols0.Count);
        Assert.Equal((10.0, 11.0, 1.0), (cols0[0].BottomY, cols0[0].SurfaceY, cols0[0].Depth));
        Assert.Equal((20.0, 20.5, 0.5), (cols0[1].BottomY, cols0[1].SurfaceY, cols0[1].Depth));
        Assert.True(WorldFinds.InWater(new(2.2, 10.5, 2.2)));
        Assert.False(WorldFinds.InWater(new(2.2, 15.0, 2.2)));
        Assert.True(WorldFinds.InWater(new(2.2, 20.25, 2.2)));

        // Mode 1: x in [12, 16), z in [0, 4) -> gx=1, gz=0
        Assert.True(WorldFinds.InWater(new(13.0, 16.0, 1.0)));
        Assert.False(WorldFinds.InWater(new(9.0, 16.0, 1.0)));

        // Mode 2: tx=2 (x=[16,24)), gx=2 (lx in [8,12) -> x=[20,22)), gz=1 (lz in [4,8) -> z=[2,4))
        Assert.True(WorldFinds.InWater(new(20.5, 5.5, 2.5)));
        Assert.False(WorldFinds.InWater(new(16.5, 5.5, 0.5)));

        // Mode 3: tx=3 (x=[24,32)), gx=5 (lx in [10,12) -> x=[29,30)), gz=2 (lz in [4,6) -> z=[2,3))
        var hit3 = WorldFinds.WaterAt(new(29.25, 51.0, 2.25));
        Assert.NotNull(hit3);
        Assert.Equal(51.5, hit3!.Value.SurfaceY, 6);
        Assert.Null(WorldFinds.WaterAt(new(25.25, 51.0, 2.25)));

        // Mode 4: tx=0, tz=1 (x=[0,8), z=[8,16)), lx=3 (x=[1.5,2.0)), lz=7 (z=[11.5,12.0))
        var hit4 = WorldFinds.WaterAt(new(1.75, 100.25, 11.75));
        Assert.NotNull(hit4);
        Assert.Equal(100.5, hit4!.Value.SurfaceY, 6);
        Assert.Null(WorldFinds.WaterAt(new(0.25, 100.25, 8.25)));

        // Area mask (north-to-south rows): top row samples z=[12,16), bottom row z=[0,4)
        var maskRes = WorldFinds.ReadWaterMask(new WorldBox(0, 0, 16, 16), columns: 2, rows: 2);
        Assert.NotNull(maskRes);
        Assert.False(maskRes!.HasWater(0, 0)); // centre (4, 12) dry in sub 32
        Assert.False(maskRes.HasWater(1, 0));  // centre (12, 12) dry
        Assert.True(maskRes.HasWater(0, 1));   // centre (4, 4) in sub 0 (highest surface = 20.5)
        Assert.Equal(20.5f, maskRes.SurfaceY[1 * 2 + 0], 3);
        Assert.False(maskRes.HasWater(1, 1));  // centre (12, 4) is gz=1 in mode 1 (dry)
    }

    // ---- Shipped Caves: VoxelTileDecoder + VoxelWorldModel roof & cave mask ----

    private sealed class BitWriter
    {
        private ulong _acc;
        private int _n;
        private readonly List<byte> _out = [];
        public void Put(int v, int bits)
        {
            _acc |= ((ulong)(uint)v & ((1UL << bits) - 1UL)) << _n;
            _n += bits;
            while (_n >= 8) { _out.Add((byte)_acc); _acc >>= 8; _n -= 8; }
        }
        public void Gamma(int v)
        {
            var bl = 0;
            for (var t = v; t > 0; t >>= 1) bl++;
            for (var i = bl - 2; i >= 0; i--)
            {
                Put(1, 1);
                Put((v >> i) & 1, 1);
            }
            Put(0, 1);
        }
        public byte[] Finish()
        {
            if (_n > 0) _out.Add((byte)_acc);
            return [.. _out];
        }
    }

    private static byte[] BuildUniformColumn(params (int Blocks, byte Mat, byte? Fill)[] runs)
    {
        var w = new BitWriter();
        var payload = new List<byte>();
        var height = 0;
        foreach (var (count, mat, fill) in runs)
        {
            height += count;
            w.Gamma(count);
            w.Put(0, 1); // uniform
            w.Put(1, 1); // new value
            w.Put(fill.HasValue ? 1 : 0, 1);
            payload.Add(mat);
            if (fill.HasValue) payload.Add(fill.Value);
        }
        var ctrl = w.Finish();
        var buf = new byte[4 + ctrl.Length + payload.Count];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), (ushort)ctrl.Length);
        ctrl.CopyTo(buf, 4);
        payload.CopyTo(buf, 4 + ctrl.Length);
        return buf;
    }

    private static byte[] BuildVoxelTile(int blocksX, int blocksZ, byte[][] columns)
    {
        var headerLen = 2 + 3 * blocksX * blocksZ;
        var payload = new List<byte>();
        var offs = new int[columns.Length];
        for (var i = 0; i < columns.Length; i++)
        {
            offs[i] = payload.Count;
            payload.AddRange(columns[i]);
        }
        var buf = new byte[headerLen + payload.Count];
        buf[0] = (byte)blocksX;
        buf[1] = (byte)blocksZ;
        for (var i = 0; i < offs.Length; i++)
        {
            buf[2 + i * 3] = (byte)(offs[i] & 0xff);
            buf[2 + i * 3 + 1] = (byte)((offs[i] >> 8) & 0xff);
            buf[2 + i * 3 + 2] = (byte)((offs[i] >> 16) & 0xff);
        }
        payload.CopyTo(buf, headerLen);
        return buf;
    }

    private static byte[] BuildVoxelWorldResource(byte[] l5TileHash)
    {
        // 7 levels; tiny 16x64x16 world at L5 (1m), 1 tile per level (each level uses the same tile hash for simplicity)
        var size = VoxelWorldModel.HeaderSize + 7 * VoxelWorldModel.RefSize;
        var raw = new byte[size];
        raw[0] = 0; // Solid
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4, 4), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(8, 4), 64);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(12, 4), 16);
        for (var li = 0; li < 7; li++)
        {
            var at = VoxelWorldModel.LevelsAt + VoxelWorldModel.LevelStride * li;
            var ts = Math.Max(8, 16 * (1 << li) / 32);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(at, 4), (uint)ts);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(at + 4, 4), (uint)ts);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(at + 8, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(at + 12, 4), 1);
            var refAt = VoxelWorldModel.HeaderSize + li * VoxelWorldModel.RefSize;
            BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(at + 16, 4), refAt - (at + 16));
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(at + 20, 4), 1);
            l5TileHash.CopyTo(raw, refAt);
        }
        return raw;
    }

    private sealed class FakeVoxelSource(byte[] resBytes, byte[] hash16, byte[] tileBytes) : ShippedCavesRuntime.ISource
    {
        private readonly Guid _guid = Guid.NewGuid();
        public bool Available => true;
        public AssetKey[] List(uint type) => type == ShippedCavesRuntime.VoxelWorldType ? [new(_guid, type, 0)] : [];
        public int ResourceReads;
        public byte[]? ReadResource(AssetKey key)
        {
            ResourceReads++;
            return key.Type == ShippedCavesRuntime.VoxelWorldType && key.Part == 0 ? resBytes : null;
        }
        public byte[]? ReadBlob(byte[] hash) => hash.AsSpan().SequenceEqual(hash16) ? tileBytes : null;
    }

    // one 16 m tile: a cave under x 0..7, z 0..7 (floor at 8 m, roof at 16 m), open sky elsewhere
    private static FakeVoxelSource SimpleTerrain()
    {
        var cave = BuildUniformColumn((1, 5, null), (1, 0, null), (1, 5, null));
        var sky = BuildUniformColumn((1, 5, null));
        var hash = Enumerable.Range(20, 16).Select(i => (byte)i).ToArray();
        var source = new FakeVoxelSource(BuildVoxelWorldResource(hash), hash, BuildVoxelTile(2, 2, [cave, sky, sky, sky]));
        ShippedCavesRuntime.Reset();
        ShippedCavesRuntime.Source = source;
        return source;
    }

    [Fact]
    public void Roof_checks_take_any_finite_height()
    {
        SimpleTerrain();
        // far above the world: open sky, with the ground below
        var above = WorldFinds.RoofAt(new(3.5, 1e300, 3.5));
        Assert.Equal((false, false, 24.0), (above!.Value.UnderRoof, above.Value.InSolid, above.Value.FloorY!.Value));
        Assert.False(WorldFinds.RoofAt(new(3.5, -1e300, 3.5))!.Value.UnderRoof);
        // "however far up": the roof is found
        Assert.Equal(16.0, WorldFinds.RoofAt(new(3.5, 10.5, 3.5), maxSearchHeight: double.MaxValue)!.Value.RoofY);
        Assert.Null(WorldFinds.RoofAt(new(3.5, 10.5, 3.5), maxSearchHeight: 2)!.Value.RoofY);
    }

    [Fact]
    public void Shipped_caves_detects_terrain_roof_open_sky_solid_and_cave_area_mask()
    {
        // 2x2 block-columns (16m x 16m at L5 1m cells):
        // col (0,0) [x=0..7, z=0..7]: CAVE: 1 block solid floor (y=0..7), 1 block air (y=8..15, 8m headroom), 1 block solid roof (y=16..23, 8m thick)
        // col (1,0) [x=8..15, z=0..7]: OPEN SKY: 2 blocks solid ground (y=0..15), air above
        // col (0,1) [x=0..7, z=8..15]: OPEN SKY: 1 block solid ground
        // col (1,1) [x=8..15, z=8..15]: CAVE: 1 block solid, 2 blocks air (y=8..23), 1 block solid roof (y=24..31)
        var caveCol0 = BuildUniformColumn((1, 5, null), (1, 0, null), (1, 5, null));
        var skyCol = BuildUniformColumn((2, 5, null));
        var skyColLow = BuildUniformColumn((1, 5, null));
        var caveCol3 = BuildUniformColumn((1, 5, null), (2, 0, null), (1, 5, null));
        var tile = BuildVoxelTile(2, 2, [caveCol0, skyCol, skyColLow, caveCol3]);

        var hash = Enumerable.Range(20, 16).Select(i => (byte)i).ToArray();
        var worldRes = BuildVoxelWorldResource(hash);

        ShippedCavesRuntime.Reset();
        ShippedCavesRuntime.Source = new FakeVoxelSource(worldRes, hash, tile);

        Assert.True(WorldFinds.TerrainAvailable);

        // Inside cave (0,0) at y=10 (air between floor y=8 and roof y=16)
        var caveHit = WorldFinds.RoofAt(new(3.5, 10.5, 3.5));
        Assert.NotNull(caveHit);
        Assert.True(caveHit!.Value.UnderRoof);
        Assert.False(caveHit.Value.InSolid);
        Assert.Equal(8.0, caveHit.Value.FloorY!.Value, 6);
        Assert.Equal(16.0, caveHit.Value.RoofY!.Value, 6);
        Assert.Equal(8.0, caveHit.Value.Headroom!.Value, 6);
        Assert.True(WorldFinds.UnderTerrainRoof(new(3.5, 10.5, 3.5)));

        // Inside solid floor at y=3
        var solidHit = WorldFinds.RoofAt(new(3.5, 3.5, 3.5));
        Assert.NotNull(solidHit);
        Assert.True(solidHit!.Value.InSolid);
        Assert.False(solidHit.Value.UnderRoof);

        // Above the cave roof (open sky at y=30)
        var aboveHit = WorldFinds.RoofAt(new(3.5, 30.5, 3.5));
        Assert.NotNull(aboveHit);
        Assert.False(aboveHit!.Value.UnderRoof);
        Assert.False(aboveHit.Value.InSolid);
        Assert.Null(aboveHit.Value.RoofY);

        // Open sky column (1,0) at y=20
        Assert.False(WorldFinds.UnderTerrainRoof(new(11.5, 20.5, 3.5)));

        // 2x2 cave mask (north-to-south: row 0 = z in [8,16), row 1 = z in [0,8))
        // Request 16x16 grid over 16x16m so cellSize = 1m -> picks L5!
        var mask = WorldFinds.ReadCaveMask(new WorldBox(0, 0, 16, 16), columns: 16, rows: 16);
        Assert.NotNull(mask);
        Assert.Equal(1.0, mask!.CellMetres);
        Assert.False(mask.HasCave(2, 2));   // col (0,1) -> sky
        Assert.True(mask.HasCave(12, 2));   // col (1,1) -> cave, roof at y=24
        Assert.Equal(24.0f, mask.RoofY[2 * 16 + 12], 3);
        Assert.True(mask.HasCave(2, 12));   // col (0,0) -> cave, roof at y=16
        Assert.Equal(16.0f, mask.RoofY[12 * 16 + 2], 3);
        Assert.False(mask.HasCave(12, 12)); // col (1,0) -> sky
    }

    private static byte[] BuildCompressedBlock(byte[] mats512, byte[] fills512)
    {
        var w = new BitWriter();
        var lits = new List<byte>(); // reversed at end
        byte prev = 0, older = 0;
        var i = 0;
        while (i < 512)
        {
            var m = mats512[i];
            var run = 1;
            while (i + run < 512 && mats512[i + run] == m) run++;
            if (m == older)
            {
                w.Put(0, 1);
            }
            else
            {
                w.Put(1, 1);
                lits.Add(m);
            }
            w.Gamma(run);
            older = prev;
            prev = m;
            i += run;
        }
        i = 0;
        while (i < 512)
        {
            var m = mats512[i];
            var f = fills512[i];
            var defaultFill = m != 0 ? (byte)255 : (byte)0;
            var run = 1;
            while (i + run < 512 && mats512[i + run] == m && fills512[i + run] == f) run++;
            if (f == defaultFill)
            {
                w.Put(0, 1);
                w.Gamma(run);
                i += run;
            }
            else if (m < 128 && f > 0 && f < 255)
            {
                w.Put(1, 1);
                lits.Add(f);
                i += 1;
            }
            else
            {
                w.Put(1, 1);
                lits.Add(f);
                w.Gamma(run);
                i += run;
            }
        }
        var ctrl = w.Finish();
        var buf = new byte[ctrl.Length + lits.Count];
        ctrl.CopyTo(buf, 0);
        for (var k = 0; k < lits.Count; k++) buf[buf.Length - 1 - k] = lits[k];
        return buf;
    }

    [Fact]
    public void Shipped_caves_decodes_compressed_8x8x8_block_and_finds_sub_block_cave_roof()
    {
        // One compressed block covering y=[0..7]:
        //   ly=0..1 solid (mat=7, fill=255)
        //   ly=2..4 air (mat=0, fill=0) -> 3m cave
        //   ly=5..7 solid roof (mat=7, fill=200) -> roof starts at y=5, 3m thick
        var mats = new byte[512];
        var fills = new byte[512];
        for (var lz = 0; lz < 8; lz++)
            for (var ly = 0; ly < 8; ly++)
                for (var lx = 0; lx < 8; lx++)
                {
                    var idx = (lz << 6) | (ly << 3) | lx;
                    if (ly <= 1) { mats[idx] = 7; fills[idx] = 255; }
                    else if (ly >= 5) { mats[idx] = 7; fills[idx] = 200; }
                }
        var block = BuildCompressedBlock(mats, fills);

        var cw = new BitWriter();
        cw.Gamma(1);            // 1 block tall
        cw.Put(1, 1);           // compressed
        cw.Put(block.Length, 10);
        var ctrl = cw.Finish();
        var col = new byte[4 + ctrl.Length + block.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(col.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(col.AsSpan(2, 2), (ushort)ctrl.Length);
        ctrl.CopyTo(col, 4);
        block.CopyTo(col, 4 + ctrl.Length);

        var tile = BuildVoxelTile(1, 1, [col]);
        var solid = new byte[16];
        var n = VoxelTileDecoder.DecodeCellColumn(tile, 3, 4, ref solid);
        Assert.Equal(8, n);
        Assert.Equal(1, solid[0]);
        Assert.Equal(1, solid[1]);
        Assert.Equal(0, solid[2]);
        Assert.Equal(0, solid[3]);
        Assert.Equal(0, solid[4]);
        Assert.Equal(1, solid[5]);
        Assert.Equal(1, solid[6]);
        Assert.Equal(1, solid[7]);
    }
}

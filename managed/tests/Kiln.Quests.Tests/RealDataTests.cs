// SPDX-License-Identifier: MIT
// Optional: the whole world progress index over real game data. Set KILN_WORLD_RES to a folder of resource dumps laid out
// <type hash hex>/<guid>.<part>.bin (the knowledge query db, every keen::SceneEntityChunkResource and every
// keen::ecs::TemplateResource of a game folder, read with tools/kfc); without it the test does nothing. Nothing of the
// game's data is in the repository. The world finds check also reads the water and voxel world resources, the content blobs
// it needs as blobs/<hash bytes hex>.bin, and roofs.txt ("x y z inSolid floor roof" lines from tools/kfc's decoder, "-" for
// none) there.
using System.Globalization;
using Xunit;

namespace Kiln.QuestTests;

internal sealed class FolderBlobs(string root) : ShippedWaterRuntime.ISource, ShippedCavesRuntime.ISource
{
    private readonly FolderResources _resources = new(root);

    public bool Available => true;
    public AssetKey[] List(uint type) => _resources.List(type);
    public byte[]? ReadResource(AssetKey key) => _resources.Read(key);

    public byte[]? ReadBlob(byte[] hash16)
    {
        var f = Path.Combine(root, "blobs", Convert.ToHexStringLower(hash16) + ".bin");
        return File.Exists(f) ? File.ReadAllBytes(f) : null;
    }
}

internal sealed class FolderResources(string root) : IGameResources
{
    public bool Available => true;

    public AssetKey[] List(uint type)
    {
        var dir = Path.Combine(root, type.ToString("x8"));
        if (!Directory.Exists(dir)) return [];
        var list = new List<AssetKey>();
        foreach (var f in Directory.EnumerateFiles(dir, "*.bin"))
        {
            var parts = Path.GetFileNameWithoutExtension(f).Split('.');
            if (parts.Length == 2 && Guid.TryParse(parts[0], out var g) && uint.TryParse(parts[1], out var part))
                list.Add(new AssetKey(g, type, part));
        }
        return [.. list];
    }

    public byte[]? Read(AssetKey key)
    {
        var f = Path.Combine(root, key.Type.ToString("x8"), $"{key.Guid}.{key.Part}.bin");
        return File.Exists(f) ? File.ReadAllBytes(f) : null;
    }
}

[Collection("Flame service")]   // WorldIndex is static (WorldChestsTests)
public sealed class RealDataTests(ITestOutputHelper output)
{
    [Fact]
    public void The_index_over_real_game_data_lists_spires_shrines_roots_obelisks_and_bosses()
    {
        var dir = Environment.GetEnvironmentVariable("KILN_WORLD_RES");
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            output.WriteLine("KILN_WORLD_RES not set: skipped");
            return;
        }
        WorldIndex.Reset();
        WorldIndex.Source = new FolderResources(dir);
        WorldIndex.Data = new RawWorldData(WorldIndex.Source);   // the byte reader over the dumps (the views route needs a game)
        Assert.True(WorldIndex.Wait(bosses: true, TimeSpan.FromMinutes(5)), string.Join("; ", WorldIndex.Problems));
        var p = WorldIndex.PlacesIfBuilt!;
        output.WriteLine($"places {WorldIndex.PlacesSeconds:0.00} s, bosses {WorldIndex.BossesSeconds:0.00} s; problems: {string.Join("; ", WorldIndex.Problems)}");
        foreach (var s in p.Spires)
            output.WriteLine($"spire {s.Id} {s.Template} {s.Position} unlock {s.Unlock.Query} top {s.TopReached?.Query} beacon {s.Beacon?.Query}");
        foreach (var s in p.Shrines.Take(6)) output.WriteLine($"shrine {s.Id} {s.Kind} {s.Template} {s.Position} {s.Discovery.Query}");
        foreach (var r in (WorldIndex.Roots ?? []).Take(6)) output.WriteLine($"root {r.Id} well={r.ElixirWell} {r.Position} {r.Destruction.Query}");
        foreach (var o in p.Obelisks.Take(4)) output.WriteLine($"obelisk {o.Id} {o.Position} {o.Reading.Query}");
        var bosses = WorldIndex.Bosses!;
        var roots = WorldIndex.Roots!;
        foreach (var b in bosses.Where(b => b.Tracked)) output.WriteLine($"boss {b.Id} ({b.Spawner}) {b.Position} kill {b.Kill!.Query}");
        output.WriteLine($"{p.Spires.Count} spires, {p.Shrines.Count} shrines ({p.Shrines.Count(s => s.Position is not null)} placed), " +
                         $"{p.Roots.Count} roots ({WorldIndex.Roots!.Count(r => r.Position is not null)} placed), {p.Obelisks.Count} obelisks, " +
                         $"{bosses.Count} bosses ({bosses.Count(b => b.Tracked)} tracked), {p.QueryNames.Count} named queries");

        // what the scan keeps of the chests, and that a lookup anywhere finds them without a read
        var chests = WorldIndex.ChestsNear(new WorldPosition(5120, 0, 5120), 8000).Count;
        var with = GC.GetTotalMemory(true);
        WorldIndex.ChestChunks.Clear();
        output.WriteLine($"{chests} chests, {(with - GC.GetTotalMemory(true)) / 1024.0:0} KB kept");
        WorldIndex.Reset();
        Assert.True(chests >= 1000);

        Assert.True(p.Spires.Count >= 8);
        Assert.Contains(p.Spires, s => s.TopReached is not null && s.Beacon is not null);
        Assert.True(p.Shrines.Count >= 40);
        Assert.Contains(p.Shrines, s => s.Kind == ShrineKind.Sanctum);
        Assert.True(p.Shrines.Count(s => s.Position is not null) * 10 >= p.Shrines.Count * 9);
        Assert.True(p.Roots.Count >= 40);
        Assert.Contains(p.Roots, r => r.ElixirWell);
        Assert.True(roots.Count(r => r.Position is not null) * 10 >= p.Roots.Count * 9);
        Assert.True(bosses.Count >= 20);
        Assert.Contains(bosses, b => b.Tracked);
        Assert.Equal(bosses.Count, bosses.Select(b => b.Id).Distinct().Count());
        Assert.Equal(p.Shrines.Count, p.Shrines.Select(s => s.Id).Distinct().Count());
    }

    [Fact]
    public void World_finds_over_real_game_data_match_the_counts_the_water_and_the_shipped_terrain()
    {
        var dir = Environment.GetEnvironmentVariable("KILN_WORLD_RES");
        if (string.IsNullOrEmpty(dir) || !File.Exists(Path.Combine(dir, "roofs.txt")))
        {
            output.WriteLine("KILN_WORLD_RES not set or without roofs.txt: skipped");
            return;
        }
        try
        {
            WorldIndex.Reset();
            WorldIndex.Source = new FolderResources(dir);
            WorldIndex.Data = new RawWorldData(WorldIndex.Source);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var before = GC.GetTotalMemory(true);
            Assert.True(WorldFinds.WhenReady(TimeSpan.FromMinutes(10)).GetAwaiter().GetResult(), string.Join("; ", WorldIndex.Problems));
            var kept = (GC.GetTotalMemory(true) - before) / 1048576.0;
            output.WriteLine($"indexed in {clock.Elapsed.TotalSeconds:0.0} s, {kept:0} MB kept (with the progress index), " +
                             $"{PlacedIndex.Current.Chunks.Values.Sum(c => (long)c.Items.Length):N0} placements; problems: {string.Join("; ", WorldIndex.Problems)}");

            var world = WorldBox.WholeWorld;
            int Count(WorldFindKind kind)
            {
                clock.Restart();
                var n = WorldFinds.InBox(world, kind).Count;
                output.WriteLine($"{kind.DisplayName}: {n} in the whole world, {clock.Elapsed.TotalMilliseconds:0.0} ms");
                return n;
            }
            Assert.Equal(3364, Count(WorldFindKind.Chests));
            Assert.Equal(99, Count(WorldFindKind.PearlClams));
            Assert.Equal(38, Count(WorldFindKind.FishingSpots));
            Assert.Equal(589, Count(WorldFindKind.LoreNotes));
            Assert.Equal(257, Count(WorldFindKind.SecretDoors));
            Assert.Equal(38, Count(WorldFindKind.ByComponent("fishingSpot")));

            // every placed fishing spot lies at the surface of shipped water
            ShippedWaterRuntime.Reset();
            ShippedWaterRuntime.Source = new FolderBlobs(dir);
            var far = 0.0;
            foreach (var spot in WorldFinds.InBox(world, WorldFindKind.FishingSpots))
            {
                var columns = WorldFinds.WaterColumnsAt(spot.Position.X, spot.Position.Z);
                Assert.True(columns.Count > 0, $"no water under the fishing spot at {spot.Position}");
                far = Math.Max(far, columns.Min(c => Math.Abs(c.SurfaceY - spot.Position.Y)));
            }
            output.WriteLine($"fishing spots are within {far:0.00} m of a water surface");
            Assert.True(far <= 1.0);

            // terrain roofs agree with tools/kfc's own reading of the same tiles
            ShippedCavesRuntime.Reset();
            ShippedCavesRuntime.Source = new FolderBlobs(dir);
            int points = 0, roofed = 0, solid = 0;
            clock.Restart();
            foreach (var line in File.ReadLines(Path.Combine(dir, "roofs.txt")))
            {
                var f = line.Split(' ');
                double D(int i) => double.Parse(f[i], CultureInfo.InvariantCulture);
                double? N(int i) => f[i] == "-" ? null : D(i);
                var at = new WorldPosition(D(0), D(1), D(2));
                var hit = WorldFinds.RoofAt(at, minHeadroom: 0, maxSearchHeight: 4096);
                Assert.True(hit is not null, $"no answer at {at}");
                Assert.True(hit!.Value.InSolid == (f[3] == "1"), $"in solid differs at {at}: {hit}");
                if (hit.Value.InSolid) solid++;
                else
                {
                    Assert.True(hit.Value.FloorY == N(4) && hit.Value.RoofY == N(5), $"at {at}: floor {hit.Value.FloorY} roof {hit.Value.RoofY}, expected {line}");
                    if (hit.Value.RoofY is not null) roofed++;
                }
                points++;
            }
            output.WriteLine($"{points} points agree with tools/kfc ({solid} in solid terrain, {roofed} under a roof), {clock.Elapsed.TotalMilliseconds / Math.Max(1, points):0.00} ms a point");
            Assert.True(points >= 200 && solid > 0 && roofed > 0 && roofed < points - solid);
        }
        finally
        {
            WorldIndex.Reset();
            ShippedWaterRuntime.Reset();
            ShippedCavesRuntime.Reset();
        }
    }
}

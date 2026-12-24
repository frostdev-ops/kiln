// SPDX-License-Identifier: MIT
// Lab only. /bs commands for drive.py beside this file: many Flame Altars whose build zones are larger than the game's, a
// world save right after a load, world saves that fail and are tried again while items move, and what the next start reads.
// Every command ends with one kiln.log line "bigsave-test: DONE <what> ..." or "bigsave-test: FAIL <what> ...".
//   bs ground <x> <z>     the ground's height there
//   bs altar <x> <z>      a Flame Altar on the ground there: "zone <index> ..."
//   bs edit <index>       pits, a hollow and a mound inside that zone, in the game's own area and in the ring around it
//   bs read <name> <index>  the cells of those edits and of untouched ground in the zone, hashed into cells-<name>-<index>.json
//   bs zones              how many Flame Altars have a zone, and how large
//   bs save               a world save, and what became of it
//   bs chest              a chest at the first altar with two stacks in it
//   bs ready              waits until the player's extra storage takes items (a new character's: from its first world save on)
//   bs round <n> <item>   a world save whose first <n> tries fail (this mod holds the world file open without sharing it for
//                         writing), with the stack of <item> moved from the chest into the extra storage after the first one
//   bs count              what the chest and the extra storage hold, and the round the world's mod data names
//   bs forever            a world save whose tries all fail: the server has to end by itself
// With a file named "save" in its data folder it asks for a world save as soon as the world is loaded: "DONE start-save ...".
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Kiln;

namespace BigSaveTest;

public sealed class Marker
{
    public int Round { get; set; }
}

public sealed class Zone
{
    public double[] Altar { get; set; } = [];

    /// <summary>The ground at each of the edits, then at each untouched place, before anything was dug.</summary>
    public List<double[]> Ground { get; set; } = [];
}

public sealed class Plan
{
    public List<Zone> Zones { get; set; } = [];
    public double[]? Chest { get; set; }
}

public sealed class BigSaveTestMod : Mod
{
    private const string Altar = "Home_Base_FlameAltar", Chest = "Prop_Decoration_T1_Storage_24";
    private const string Logs = "Material_T1_Wood_Logs", Charcoal = "Material_T1_Charcoal";
    private const float Side = 160, Height = 240;  // metres; the game's own for a level 1 altar is 40. High, for mountain ground
    private static readonly BuildOptions Edit = new() { Flags = BuildFlags.InBases, Journal = false };

    private Plan _plan = new();
    private PlayerStorage? _bag;
    private IDisposable? _cmd;
    private bool _busy;

    private string PlanFile => Path.Combine(Context.DataDirectory, "plan.json");

    public override void OnBoot(BootContext boot)
    {
        var staged = BootDefinitions.For(boot).Define("large", new BaseRulesBlock { MinimumAltars = 16, Sizes = [new AltarSize(1, new Vector3(Side, Height, Side))] });
        if (!staged.Ok) throw new InvalidOperationException($"bigsave-test: the enlarged zones were not staged: {staged.Reason}");
    }

    public override void OnLoad()
    {
        if (Mods.Side != ModSide.Server) return;
        Directory.CreateDirectory(Context.DataDirectory);
        if (File.Exists(PlanFile)) _plan = JsonSerializer.Deserialize<Plan>(File.ReadAllText(PlanFile))!;
        _bag = Items.RegisterPlayerStorage("bag", 8, StorageFilter.Any);
        _cmd = Commands.Register("bs", Run, CommandPermission.Everyone, usage: "ground | altar | edit | read | zones | save | chest | ready | round | count | forever", description: "bigsave-test (lab)");
        if (File.Exists(Path.Combine(Context.DataDirectory, "save"))) Events.On<WorldLoadedEvent>(e => { _ = Finish("start-save", Save()); });
    }

    public override void OnUnload() => _cmd?.Dispose();

    private void Say(string line) => Log.Info("bigsave-test: " + line);
    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private void Run(CommandContext c)
    {
        var what = c.Args.Count > 0 ? c.Args[0] : "";
        double N(int i) => double.Parse(c.Args[i], CultureInfo.InvariantCulture);
        if (_busy) { Say($"FAIL {what} busy"); return; }
        var player = c.Source.IsPlayer ? c.Source.Player : throw new CommandException("a player's command");
        var work = what switch
        {
            "ground" => GroundAt(N(1), N(2)),
            "altar" => PlaceAltar(N(1), N(2)),
            "edit" => EditZone((int)N(1)),
            "read" => ReadZone(c.Args[1], (int)N(2)),
            "zones" => Task.FromResult(Zones()),
            "save" => Save(),
            "chest" => PlaceChest(),
            "ready" => Ready(player),
            "round" => Round(player, (int)N(1), c.Args[2]),
            "count" => Task.FromResult(Count(player)),
            "forever" => Forever(),
            _ => throw new CommandException("ground | altar | edit | read | zones | save | chest | ready | round | count | forever"),
        };
        _ = Finish(what, work);
        c.Reply("started");
    }

    private async Task Finish(string what, Task<string> work)
    {
        _busy = true;
        try { Say($"DONE {what} {await work}"); }
        catch (Exception e) { Say($"FAIL {what} {e.GetType().Name}: {e.Message}"); }
        finally { _busy = false; }
    }

    /// <summary>Until <paramref name="done"/> or the time is up; true: done.</summary>
    private async Task<bool> Until(double seconds, Func<bool> done)
    {
        for (var sw = Stopwatch.StartNew(); sw.Elapsed.TotalSeconds < seconds; await Context.Scheduler.NextTick())
            if (done()) return true;
        return done();
    }

    // ---- altars and terrain ----------------------------------------------------------------------------------------

    private static async Task<double> Ground(double x, double z)
    {
        var box = Build.BoxBetween(new WorldPosition(x, 600, z), new WorldPosition(x, 1200, z));
        if (await Build.Load(box, TimeSpan.FromSeconds(20)))
        {
            var cells = await Build.ReadAsync(box);
            for (var y = box.SizeY - 1; y >= 0; y--)
                if (cells[y].Fill > 0 && cells[y].Material is > 0 and < 128) return Build.CornerOf(new CellPos(box.X, box.Y + y, box.Z)).Y + cells[y].Fill / 255.0 * 0.5;
        }
        throw new InvalidOperationException($"no ground at {F(x)}, {F(z)}");
    }

    private static async Task<string> GroundAt(double x, double z) => $"y={F(await Ground(x, z))}";

    private async Task<string> PlaceAltar(double x, double z)
    {
        var y = await Ground(x, z);
        var zoned = new Zone { Altar = [x, y, z] };
        foreach (var (dx, dz) in Edits.Select(e => (e.X, e.Z)).Concat(Untouched))
        {
            zoned.Ground.Add([x + dx, await Ground(x + dx, z + dz), z + dz]);
            if (Math.Abs(zoned.Ground[^1][1] - y) > 100) throw new InvalidOperationException($"too steep: the ground is {F(zoned.Ground[^1][1] - y)} m off at {F(dx)}, {F(dz)}");
        }
        var placed = Build.PlaceProp(Altar, new WorldPosition(x, y + 0.05, z), null, 0, new BuildOptions { Flags = BuildFlags.AllowAltars | BuildFlags.InBases });
        PlayerBase? zone = null;
        if (!await Until(20, () => (zone = Build.Bases.FirstOrDefault(b => b.Altar == placed && b.Half.X > 0)) is not null))
            throw new InvalidOperationException($"{placed} made no zone in 20 s");
        if (Math.Abs(zone!.Half.X * 2 - Side) > 0.01f) throw new InvalidOperationException($"the zone is {F(zone.Half.X * 2)} m wide, not {F(Side)}: the base rule is not in");
        _plan.Zones.Add(zoned);
        File.WriteAllText(PlanFile, JsonSerializer.Serialize(_plan));
        return $"zone {_plan.Zones.Count - 1} at {F(x)} {F(y)} {F(z)}";
    }

    private static string Zones() =>
        $"{Build.Bases.Count} [{string.Join(" ", Build.Bases.GroupBy(b => b.Half.X * 2).Select(g => $"{F(g.Key)} m x{g.Count()}"))}]";

    // From the altar, in metres: what is dug (a sphere, its middle this far above the ground) or, with a material, put there. The
    // game's own zone ends at 20, this mod's at 80. Every edit lies inside: what a player builds outside is not saved, as ever.
    private static readonly (double X, double Up, double Z, double R, byte Material)[] Edits =
    [
        (12, 0, 12, 2, 0), (60, 0, 5, 2.5, 0), (-5, 0, 62, 2, 0), (-64, 0, -60, 3, 0), (74, 0, 73, 2, 0),
        (30, -12, -58, 2.5, 0),  // a hollow under the ground
        (-58, 1, 30, 2, 2),      // a mound of stone
    ];

    // Nobody touched the ground here: columns from the altar outwards, the corners of the zone and beside the edits.
    private static readonly (double X, double Z)[] Untouched = [(25, -25), (45, 45), (-45, 5), (60, 20), (75, -75), (-75, 75), (-75, -30), (5, -70)];

    private async Task<string> EditZone(int index)
    {
        long changed = 0;
        foreach (var (e, ground) in Edits.Zip(_plan.Zones[index].Ground))
        {
            var at = new WorldPosition(ground[0], ground[1] + e.Up, ground[2]);
            var r = e.Material == 0 ? await Build.Dig(BuildShape.Sphere(at, e.R), Edit) : await Build.Add(BuildShape.Sphere(at, e.R), e.Material, Edit);
            if (!r.Changed) throw new InvalidOperationException($"zone {index}: the edit at {F(e.X)}, {F(e.Z)} changed nothing ({r.Reason})");
            changed += r.CellsChanged;
        }
        return $"zone {index}: {Edits.Length} edits, {changed} cells";
    }

    private async Task<string> ReadZone(string name, int index)
    {
        var cells = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var names = Edits.Select(e => $"edit {F(e.X)} {F(e.Z)}").Concat(Untouched.Select(u => $"ground {F(u.X)} {F(u.Z)}"));
        foreach (var (column, g) in names.Zip(_plan.Zones[index].Ground))
        {
            var box = Build.BoxAround(new WorldPosition(g[0], g[1], g[2]), 4, 16, 4);  // every edit fits in it, and it in the zone
            var read = await Build.ReadAsync(box, TimeSpan.FromSeconds(60));
            for (var i = 0; i < read.Length; i++)
                if (read[i].Fill == 0) read[i] = Voxel.Air;  // the material of an empty cell means nothing
            var solid = read.Count(v => v.Fill > 0);
            cells[column] = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(read.AsSpan())))[..16] + $" {solid} of {read.Length}";
        }
        File.WriteAllText(Path.Combine(Context.DataDirectory, $"cells-{name}-{index}.json"), JsonSerializer.Serialize(cells));
        return $"{name} zone {index}: {cells.Count} columns";
    }

    // ---- saves -----------------------------------------------------------------------------------------------------

    private static async Task<string> Save()
    {
        var r = await Saves.Request();
        if (!r.Success) throw new InvalidOperationException($"revision {r.Revision}: {r.Error}");
        return $"revision {r.Revision} in {F(r.Duration.TotalMilliseconds)} ms, {new FileInfo(Saves.WorldFile!).Length} bytes";
    }

    /// <summary>The world file, open the way a backup program holds it: others may read it and nobody may write it. The game
    /// opens it for writing before it empties it, so the save before stays whole.</summary>
    private static FileStream Hold() => new(Saves.WorldFile!, FileMode.Open, FileAccess.Read, FileShare.Read);

    private static long Failed => Saves.Status!.Failed;

    // ---- the chest and the extra storage ---------------------------------------------------------------------------

    private EntityId ChestEntity => _plan.Chest is { } p && Spawn.Find(Spawn.Lookup(Chest)!.Id, new WorldPosition(p[0], p[1], p[2]), 1, 2) is [var one] ? one : EntityId.None;

    private static int CountOf(InventoryContents? at, string item) => at?.Count(Items.Lookup(item)!.Id) ?? -1;

    private async Task<string> PlaceChest()
    {
        var altar = _plan.Zones[0].Altar;
        var at = new WorldPosition(altar[0] + 4, await Ground(altar[0] + 4, altar[2]) + 0.05, altar[2]);
        var chest = Build.PlaceProp(Chest, at, null, 0, Edit);
        await Until(1, () => false);
        foreach (var (item, count) in new[] { (Logs, 20), (Charcoal, 10) })
        {
            var r = await Items.Give(chest, item, count);
            if (!r.Succeeded) throw new InvalidOperationException($"{item}: {r}");
        }
        var p = World.Position(chest)!.Value;
        _plan.Chest = [p.X, p.Y, p.Z];
        File.WriteAllText(PlanFile, JsonSerializer.Serialize(_plan));
        return $"{chest}: {CountOf(Items.Read(chest), Logs)} logs, {CountOf(Items.Read(chest), Charcoal)} charcoal";
    }

    private async Task<string> Ready(EntityId player)
    {
        if (!await Until(20, () => _bag!.IsReady(player))) throw new InvalidOperationException($"the extra storage is not ready: {_bag!.Status(player)}");
        return $"{_bag!.Status(player)}";
    }

    private string Count(EntityId player)
    {
        var (chest, bag) = (Items.Read(ChestEntity), _bag!.Read(player));
        return $"chest logs {CountOf(chest, Logs)} charcoal {CountOf(chest, Charcoal)}, storage logs {CountOf(bag, Logs)} charcoal {CountOf(bag, Charcoal)}, " +
               $"round {(WorldData.TryGet<Marker>("round", out var m) ? m.Round : 0)}, revision {Saves.Status!.Revision}";
    }

    private async Task<string> Round(EntityId player, int tries, string item)
    {
        if (tries is < 1 or > 4) throw new ArgumentException("1 to 4 tries: the server ends when the sixth in a row fails, and one more may fail before the file is free");
        await Save();  // a good one first: the next autosave is 30 s away then
        var chest = ChestEntity;
        var stack = Items.Read(chest)?.Slots.FirstOrDefault(s => s.Item == Items.Lookup(item)!.Id) ?? throw new InvalidOperationException($"no {item} in the chest");
        long failed = Failed, written = Saves.Status!.Written;
        var moved = "not moved";
        using (Hold())
        {
            _ = Saves.Request();  // answers with the first try's failure
            if (!await Until(30, () => Failed > failed)) throw new InvalidOperationException("no try failed in 30 s: the held file did not stop the game");
            // between two tries: the retry's world file has the stack gone from the chest, so its extra storage must have it
            var r = await Items.Move(chest, stack.Slot, _bag!.EntityOf(player));
            moved = $"{r.Status}";
            WorldData.Get<Marker>("round").Round++;
            await Until(30, () => Failed >= failed + tries);
        }
        if (!await Until(60, () => Saves.Status!.Written > written)) throw new InvalidOperationException($"no try worked in 60 s after the file was free ({Failed - failed} failed)");
        return $"{item} {moved}, {Failed - failed} tries failed, then written; {Count(player)}";
    }

    private async Task<string> Forever()
    {
        var failed = Failed;
        using var held = Hold();
        _ = Saves.Request();
        await Until(120, () => false);  // the server has ended long before
        throw new InvalidOperationException($"the server still runs after 120 s and {Failed - failed} failed tries");
    }
}

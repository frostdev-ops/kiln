// SPDX-License-Identifier: MIT
// World progress's index of the game's own data on this machine (server or client), built once per process on a
// background thread:
//   1. places: the knowledge query db and the world scene's global chunk -> spires, shrines, roots, obelisks (well under a second);
//   2. bosses: every template and every chunk of the world scene -> bosses and root positions (a few seconds); the templates are
//      read in batches first (IWorldData.Templates; fix-views-perf). The same pass keeps every chunk's chests.
// Nothing is written to disk.
// Where the data comes from (dev.32 round 3 G3b, WorldViews.cs): the registry views (the Gate's one reader) wherever they are
// open: on a server always (it waits for them while the registry stage runs, never reads the bytes); on a game client where
// no registry stage ran (the main menu, a joined game) the byte reader over kiln.assets, labelled raw and best-effort, named
// in kiln.log once. KILN_WORLD_INDEX=raw takes the byte reader everywhere (a maintainer's comparison: the G3b lab).
using System.Collections.Concurrent;
using System.Diagnostics;

namespace Kiln;

/// <summary>Where the game's resources come from: kiln.assets in the game, a folder of dumps in tests.</summary>
internal interface IGameResources
{
    bool Available { get; }
    AssetKey[] List(uint type);
    byte[]? Read(AssetKey key);
}

internal sealed class AssetResources : IGameResources
{
    public bool Available => Assets.Available;
    public AssetKey[] List(uint type) => Assets.ListResources(type);
    public byte[]? Read(AssetKey key) => Assets.ReadResource(key);
}

internal static class WorldIndex
{
    /// <summary>The source of the game's data (tests set a folder of dumps before the first use).</summary>
    internal static IGameResources Source { get; set; } = new AssetResources();

    private static readonly object Lock = new();
    private static Thread? _thread;
    private static volatile WorldCatalog? _places;
    private static volatile IReadOnlyList<Boss>? _bosses;
    private static volatile IReadOnlyList<ShroudRoot>? _roots;
    private static volatile WorldIndexState _placesState, _bossesState;
    private static double _placesSeconds, _bossesSeconds;
    private static readonly List<string> ProblemList = new();
    private static readonly ConcurrentDictionary<Guid, TemplateData?> Templates = new();
    private static readonly object TemplateTableLock = new();
    private static readonly Dictionary<Guid, int> TemplateIndices = new();
    private static TemplateData[] _templateSnapshot = [];
    private static volatile SceneInfo? _scene;
    private static volatile IWorldData? _data;
    private static volatile IReadOnlyList<QueryRecord>? _queries;
    private static int _generation;

    /// <summary>Tests: the route a test gives (null: chosen at the build's start, Choose).</summary>
    internal static IWorldData? Data { get; set; }

    /// <summary>The route the index read (null before the build chose one): "views" or "raw".</summary>
    internal static string? Route => _data?.Route;

    /// <summary>How long a server waits for its registry views (they open after the registry stage) before the index fails.</summary>
    internal static TimeSpan ViewsWait = TimeSpan.FromMinutes(3);

    /// <summary>The world scene: its GUID (the byte reader's key), the number of regular chunks per side, the global chunk's
    /// part, and its view id (the views' key: part k is "&lt;id&gt;.p&lt;k&gt;").</summary>
    internal sealed record SceneInfo(Guid Guid, int Width, int Global, string? ViewId = null);

    /// <summary>The scene of a chunked resource whose last part is <paramref name="global"/>: the others a square grid.</summary>
    internal static SceneInfo SceneOf(Guid guid, int global, string? viewId)
    {
        var width = (int)Math.Round(Math.Sqrt(global));
        if (width * width != global) Problem($"the world scene has {global} regular chunks, not a square grid: chest lookups are off");
        return new SceneInfo(guid, width * width == global ? width : 0, global, viewId);
    }

    /// <summary>Where this build reads the game's data: the views where they answer (a server waits for them), else (a game
    /// client before a registry stage, a game without kiln.registry) the byte reader, labelled.</summary>
    private static IWorldData Choose()
    {
        if (Data is { } given) return given;
        if (Environment.GetEnvironmentVariable("KILN_WORLD_INDEX") is "raw")
        {
            QuestsInternals.Info("world progress: KILN_WORLD_INDEX=raw: the index reads the game's bytes itself (the raw route, a maintainer's comparison)");
            return new RawWorldData(Source);
        }
        var until = DateTime.UtcNow + ViewsWait;
        while (true)
        {
            if (ViewWorldData.Open(out var why, out var registry)) return new ViewWorldData(Source);
            var client = Mods.Side == ModSide.Client;
            if (!registry || client)
            {
                QuestsInternals.Info($"world progress: the registry views do not answer here ({why}): the index reads the game's bytes itself, " +
                                     "a raw best-effort read (outside the Gate's views; a game client before a registry stage)");
                return new RawWorldData(Source);
            }
            if (DateTime.UtcNow >= until) throw new InvalidDataException($"the registry views did not open within {ViewsWait.TotalSeconds:0} s ({why})");
            Thread.Sleep(500);
        }
    }

    public const double ChunkSize = 256;

    public static WorldIndexState PlacesState => _placesState;
    public static WorldIndexState BossesState => _bossesState;
    public static double PlacesSeconds => _placesSeconds;
    public static double BossesSeconds => _bossesSeconds;

    public static IReadOnlyList<string> Problems
    {
        get
        {
            lock (ProblemList) return ProblemList.ToArray();
        }
    }

    private static void Problem(string s)
    {
        lock (ProblemList)
            if (ProblemList.Count < 32) ProblemList.Add(s);
        QuestsInternals.Warn("world progress: " + s);
    }

    /// <summary>Spires, shrines, roots, obelisks; null until built.</summary>
    public static WorldCatalog? Places
    {
        get
        {
            EnsureStarted();
            return _places;
        }
    }

    /// <summary>The game's named knowledge queries the places were built from (null until read); the knowledge categories
    /// look a requirement that is a named query up in them (KnowledgeCategories.cs).</summary>
    public static IReadOnlyList<QueryRecord>? Queries => _queries;

    /// <summary>The places when built, without starting the build.</summary>
    public static WorldCatalog? PlacesIfBuilt => _places;

    /// <summary>Roots with positions once the full scan ran, else the roots of <see cref="Places"/>.</summary>
    public static IReadOnlyList<ShroudRoot>? Roots => _roots ?? Places?.Roots;

    public static IReadOnlyList<Boss>? Bosses
    {
        get
        {
            EnsureStarted();
            return _bosses;
        }
    }

    /// <summary>Starts the build once (any thread); cheap afterwards.</summary>
    public static void EnsureStarted()
    {
        if (_thread is not null) return;
        lock (Lock)
        {
            if (_thread is not null) return;
            _placesState = _bossesState = WorldIndexState.Building;
            _thread = new Thread(Run) { IsBackground = true, Name = "kiln world progress index", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }
    }

    /// <summary>Blocks until the places (or also the bosses) are built or failed. Not on the tick thread.</summary>
    public static bool Wait(bool bosses, TimeSpan timeout)
    {
        EnsureStarted();
        var until = Until(DateTime.UtcNow, timeout);
        while (DateTime.UtcNow < until)
        {
            var s = bosses ? _bossesState : _placesState;
            if (s is WorldIndexState.Ready or WorldIndexState.Failed) return s == WorldIndexState.Ready;
            Thread.Sleep(20);
        }
        return false;
    }

    // now + the wait, held inside DateTime's range (years 1 to 9999: the format's limit, not Kiln's), as Build.Load holds
    // its own: a wait past its end (TimeSpan.MaxValue) threw ArgumentOutOfRangeException before 0.2.0-dev.32.18 and is a
    // deadline never reached now; so is Timeout.InfiniteTimeSpan (-1 ms), .NET's "no end" (before, false at once). Any
    // other negative wait has already run out.
    internal static DateTime Until(DateTime now, TimeSpan wait) =>
        wait == Timeout.InfiniteTimeSpan || wait >= DateTime.MaxValue - now ? DateTime.MaxValue
        : wait <= DateTime.MinValue - now ? DateTime.MinValue : now + wait;

    private static void Run()
    {
        try
        {
            if (!Source.Available)
            {
                Problem("kiln.assets is not loaded: the game's data cannot be read");
                _placesState = _bossesState = WorldIndexState.Failed;
                return;
            }
            var data = _data = Choose();
            var sw = Stopwatch.StartNew();
            var queries = data.Queries();
            _queries = queries;
            var scene = data.Scene() ?? throw new InvalidDataException("no world scene (keen::SceneEntityChunkResource) in the game's data");
            _scene = scene;
            var global = Chunk(scene.Global, all: false, want: null).Placements;
            Prefetch(global.Select(p => p.Template));
            var catalog = WorldCatalogBuilder.Places(queries, global, TemplateOf, ScopeOf, SkillPointsOf, new ProblemSink());
            _places = catalog;
            _placesSeconds = sw.Elapsed.TotalSeconds;
            _placesState = WorldIndexState.Ready;
            QuestsInternals.Info($"world progress: {catalog.Spires.Count} spires, {catalog.Shrines.Count} flame shrines and sanctums, " +
                                 $"{catalog.Roots.Count} shroud roots, {catalog.Obelisks.Count} obelisks from the game's data in {_placesSeconds:0.00} s ({data.Route})");
            try
            {
                RunBosses(scene, catalog);
            }
            catch (Exception e)
            {
                Problem($"bosses: {e.GetType().Name}: {e.Message}");
                _bossesState = WorldIndexState.Failed;
            }
        }
        catch (Exception e)
        {
            Problem($"index: {e.GetType().Name}: {e.Message}");
            if (_placesState != WorldIndexState.Ready) _placesState = WorldIndexState.Failed;
            _bossesState = WorldIndexState.Failed;
        }
    }

    private static void RunBosses(SceneInfo scene, WorldCatalog catalog)
    {
        var sw = Stopwatch.StartNew();
        var all = new List<TemplateData>();
        var guids = _data!.Templates().ToList();
        Prefetch(guids);
        foreach (var g in guids)
            if (TemplateOf(g) is { } t)
                all.Add(t);
        var placers = WorldCatalogBuilder.BossPlacers(all);
        var placements = new List<ScenePlacement>();
        foreach (var part in ScanOrder(scene.Global))
        {
            try
            {
                placements.AddRange(ReadChunk(part, placers.ContainsKey));
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException)
            {
                Problem($"chunk {part}: {e.Message}");
            }
        }
        placements = [.. placements.OrderBy(p => p.Chunk)];   // whatever order the scan took: a root's first placement gives its position
        var bosses = WorldCatalogBuilder.Bosses(placements, placers, ScopeOf);
        _roots = WorldCatalogBuilder.WithPositions(catalog.Roots, placements);
        _bosses = bosses;
        _bossesSeconds = sw.Elapsed.TotalSeconds;
        _bossesState = WorldIndexState.Ready;
        QuestsInternals.Info($"world progress: {bosses.Count} boss placements ({bosses.Count(b => b.Tracked)} with a kill record) from " +
                             $"{all.Count} templates and {scene.Global + 1} chunks in {_bossesSeconds:0.00} s ({_data.Route})");
    }

    private sealed class ProblemSink : ICollection<string>
    {
        public int Count => 0;
        public bool IsReadOnly => false;
        public void Add(string item) => Problem(item);
        public void Clear() { }
        public bool Contains(string item) => false;
        public void CopyTo(string[] array, int arrayIndex) { }
        public bool Remove(string item) => false;
        public IEnumerator<string> GetEnumerator() => Enumerable.Empty<string>().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // ---- reads ----

    /// <summary>A template's world progress facts by its game GUID; null for none, and while the index has not chosen its route
    /// (this starts the index: a boss killed in the first moments of a world is not looked up before it).</summary>
    internal static TemplateData? TemplateOf(Guid guid)
    {
        if (guid == Guid.Empty) return null;
        if (_data is not { } data)
        {
            EnsureStarted();
            return null;
        }
        return Templates.GetOrAdd(guid, g =>
        {
            try
            {
                return data.Template(g);
            }
            catch (InvalidDataException e)
            {
                Problem($"template {g}: {e.Message}");
                return null;
            }
        });
    }

    /// <summary>The templates not looked up yet, read in batches (fix-views-perf: the views route read each template's fields one call
    /// each); a batch that fails leaves its templates to <see cref="TemplateOf"/>, one at a time.</summary>
    private static void Prefetch(IEnumerable<Guid> guids)
    {
        if (_data is not { } data) return;
        var missing = guids.Where(g => g != Guid.Empty && !Templates.ContainsKey(g)).Distinct().ToList();
        if (missing.Count == 0) return;
        try
        {
            foreach (var (g, t) in data.Templates(missing)) Templates.TryAdd(g, t);
        }
        catch (InvalidDataException e)
        {
            Problem($"templates: {e.Message}");
        }
    }

    private static (Guid[] Templates, List<ScenePlacement> Placements) Chunk(int part, bool all, Func<Guid, bool>? want, bool withLoot = false)
    {
        var scene = _scene ?? throw new InvalidOperationException("no scene yet");
        return (_data ?? throw new InvalidOperationException("no route yet")).Chunk(scene, part, all, want, withLoot);
    }

    internal static ProgressScope ScopeOf(uint id)
    {
        try
        {
            if (Knowledge.Available && Knowledge.Info(id) is { } i)
            {
                if ((i.Flags & KnowledgeObjectFlags.World) != 0)
                    return (i.Flags & KnowledgeObjectFlags.Twin) != 0 ? ProgressScope.Both : ProgressScope.World;
                if ((i.Flags & KnowledgeObjectFlags.Player) != 0) return ProgressScope.Character;
            }
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
        }
        return ProgressScope.World;
    }

    private static int SkillPointsOf(uint id)
    {
        try
        {
            return Knowledge.Available && Knowledge.Info(id) is { } i ? i.SkillPoints : 0;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            return 0;
        }
    }

    // ---- chests & placed things ----
    // The background scan reads every chunk of the scene once (every placed entity and its loot id) and keeps both the chests
    // (exact WorldProgress.Chests list) and a compact per-chunk placement index for WorldFinds. Lookups NEVER read chunks
    // synchronously on the calling (tick) thread: any unindexed chunk is prioritized for the background scan and answered from
    // memory once indexed.

    /// <summary>One compact placed entity kept in memory for unified box/radius lookups.</summary>
    internal readonly record struct PlacedRecord(int Chunk, int TemplateIndex, uint LootId, double X, double Y, double Z);

    /// <summary>A chunk's placed entities, or why it did not read (retried off-thread after RetryAt).</summary>
    internal sealed record PlacedChunk(PlacedRecord[] Items, string? Error = null, long RetryAt = 0);

    /// <summary>A chunk's chests, or why it did not read (retried off-thread after RetryAt).</summary>
    internal sealed record ChestChunk((ScenePlacement P, TemplateData T)[] Chests, string? Error = null, long RetryAt = 0);

    /// <summary>How long a chunk that did not read is left alone before an off-thread retry.</summary>
    private static readonly TimeSpan ChunkRetry = TimeSpan.FromSeconds(30);

    internal static readonly ConcurrentDictionary<int, ChestChunk> ChestChunks = new();
    internal static readonly ConcurrentDictionary<int, PlacedChunk> PlacedChunks = new();
    private static readonly ConcurrentDictionary<int, byte> RetryingChunks = new();
    private static readonly ConcurrentQueue<int> Sooner = new();   // chunks the scan takes before the next in line
    private static readonly HashSet<string> ToldEarly = new();     // the mods kiln.log named for asking before the places were read

    private static int RegisterTemplate(TemplateData t)
    {
        lock (TemplateTableLock)
        {
            if (TemplateIndices.TryGetValue(t.Guid, out var idx)) return idx;
            idx = _templateSnapshot.Length;
            var next = new TemplateData[idx + 1];
            Array.Copy(_templateSnapshot, next, idx);
            next[idx] = t;
            TemplateIndices[t.Guid] = idx;
            Volatile.Write(ref _templateSnapshot, next);
            return idx;
        }
    }

    /// <summary>The scene's chunks for the background scan: in order, those of <see cref="Sooner"/> first.</summary>
    private static IEnumerable<int> ScanOrder(int global)
    {
        var done = new bool[global + 1];
        for (var next = 0; next <= global;)
        {
            if (!Sooner.TryDequeue(out var part)) part = next++;
            if (part < 0 || part > global || done[part]) continue;
            done[part] = true;
            yield return part;
        }
    }

    /// <summary>Reads a chunk on the background worker, keeps its chests and placed records, and returns only the placements
    /// needed for boss/root indexing. Throws what the read threw.</summary>
    private static List<ScenePlacement> ReadChunk(int part, Func<Guid, bool>? want)
    {
        try
        {
            var placements = Chunk(part, all: true, want, withLoot: true).Placements;
            Prefetch(placements.Select(p => p.Template));
            var placed = new List<PlacedRecord>(placements.Count);
            var chests = new List<(ScenePlacement P, TemplateData T)>();
            var bossHits = new List<ScenePlacement>();
            foreach (var p in placements)
            {
                if (TemplateOf(p.Template) is { } t)
                {
                    var ti = RegisterTemplate(t);
                    placed.Add(new PlacedRecord(part, ti, p.LootId, p.Position.X, p.Position.Y, p.Position.Z));
                    if (p.LootId != 0 && t.IsChest) chests.Add((p, t));
                }
                if (p.Triggers.Count > 0 || (want is not null && want(p.Template)))
                    bossHits.Add(p);
            }
            PlacedChunks[part] = new([.. placed]);
            ChestChunks[part] = new([.. chests]);
            return bossHits;
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException)
        {
            var msg = $"chunk {part} of the world scene did not read: {e.Message}";
            var retryAt = Environment.TickCount64 + (long)ChunkRetry.TotalMilliseconds;
            var failedChest = new ChestChunk([], msg, retryAt);
            var failedPlaced = new PlacedChunk([], msg, retryAt);
            ChestChunks.AddOrUpdate(part, failedChest, (_, was) => was.Error is null ? was : failedChest);
            PlacedChunks.AddOrUpdate(part, failedPlaced, (_, was) => was.Error is null ? was : failedPlaced);
            throw;
        }
    }

    /// <summary>Schedules a single off-thread retry for a failed chunk whose cooldown elapsed (never reads on the calling thread).</summary>
    private static void ScheduleChunkRetry(int part)
    {
        var gen = Volatile.Read(ref _generation);
        if (!RetryingChunks.TryAdd(part, 0)) return;
        ThreadPool.QueueUserWorkItem(state =>
        {
            try
            {
                if (Volatile.Read(ref _generation) != gen || _data is null || _scene is null) return;
                ReadChunk(part, want: null);
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException)
            {
                // Recorded in ChestChunks/PlacedChunks with refreshed RetryAt
            }
            finally
            {
                RetryingChunks.TryRemove(part, out _);
            }
        });
    }

    private static (ScenePlacement P, TemplateData T)[] ChestsOf(int part)
    {
        if (!ChestChunks.TryGetValue(part, out var c))
        {
            Sooner.Enqueue(part);
            return [];
        }
        if (c.Error is not null)
        {
            if (Environment.TickCount64 >= c.RetryAt) ScheduleChunkRetry(part);
            throw new InvalidDataException(c.Error);
        }
        return c.Chests;
    }

    /// <summary>The regular chunks intersecting a horizontal rectangle.</summary>
    private static IEnumerable<int> BoxParts(SceneInfo scene, double minX, double minZ, double maxX, double maxZ)
    {
        var x0 = (int)Math.Floor(minX / ChunkSize);
        var x1 = (int)Math.Floor(maxX / ChunkSize);
        var z0 = (int)Math.Floor(minZ / ChunkSize);
        var z1 = (int)Math.Floor(maxZ / ChunkSize);
        for (var cz = Math.Max(0, z0); cz <= Math.Min(scene.Width - 1, z1); cz++)
            for (var cx = Math.Max(0, x0); cx <= Math.Min(scene.Width - 1, x1); cx++)
                yield return cz * scene.Width + cx;
    }

    /// <summary>The chunks the square around a circle touches.</summary>
    private static IEnumerable<int> ChestParts(SceneInfo scene, WorldPosition at, double radius) =>
        BoxParts(scene, at.X - radius, at.Z - radius, at.X + radius, at.Z + radius);

    /// <summary>True while a lookup of this circle would come too early: the places are not listed yet, or the scan still has to
    /// read one of its chunks (which it then takes next). False once nothing is left to wait for, also when a chunk or the whole
    /// index failed. Any thread; never waits.</summary>
    internal static bool ChestsPending(WorldPosition at, double radius)
    {
        EnsureStarted();
        if (_places is null) return _placesState == WorldIndexState.Building;
        if (_bossesState != WorldIndexState.Building || _scene is not { Width: > 0 } scene) return false;
        var pending = false;
        foreach (var part in ChestParts(scene, at, radius))
            if (!ChestChunks.ContainsKey(part))
            {
                Sooner.Enqueue(part);
                pending = true;
            }
        return pending;
    }

    /// <summary>True while any chunk intersecting <paramref name="box"/> is still being indexed in the background.</summary>
    internal static bool BoxPending(WorldBox box)
    {
        EnsureStarted();
        if (_places is null) return _placesState == WorldIndexState.Building;
        if (_bossesState != WorldIndexState.Building || _scene is not { Width: > 0 } scene) return false;
        var pending = false;
        foreach (var part in BoxParts(scene, box.MinX, box.MinZ, box.MaxX, box.MaxZ))
            if (!PlacedChunks.ContainsKey(part))
            {
                Sooner.Enqueue(part);
                pending = true;
            }
        if (!PlacedChunks.ContainsKey(scene.Global))
        {
            Sooner.Enqueue(scene.Global);
            pending = true;
        }
        return pending;
    }

    /// <summary>Chest placements within <paramref name="radius"/> metres (horizontally) of a point, nearest first. Any thread;
    /// never waits and never reads chunks on the calling thread: chunks not yet indexed are prioritized for the background scan
    /// and returned once indexed.</summary>
    public static List<(ScenePlacement P, TemplateData T)> ChestsNear(WorldPosition at, double radius)
    {
        EnsureStarted();
        if (_places is null)
        {
            TellEarly();
            return [];
        }
        if (_scene is not { Width: > 0 } scene) return [];
        if (ChestsPending(at, radius)) ChestsPending(at, radius + ChunkSize);
        var found = new List<(ScenePlacement P, TemplateData T)>();
        foreach (var part in ChestParts(scene, at, radius))
            foreach (var c in ChestsOf(part))
                if (WorldCatalogBuilder.Horizontal(c.P.Position, at) <= radius)
                    found.Add(c);
        found.Sort((a, b) => WorldCatalogBuilder.Horizontal(a.P.Position, at).CompareTo(WorldCatalogBuilder.Horizontal(b.P.Position, at)));
        return found;
    }

    /// <summary>Unified non-blocking box lookup over all indexed placements (regular chunks intersecting <paramref name="box"/>
    /// plus the global chunk). Never reads chunks on the calling thread.</summary>
    internal static List<(PlacedRecord P, TemplateData T)> FindInBox(WorldBox box, WorldFindKind kind)
    {
        EnsureStarted();
        if (_places is null || _scene is not { Width: > 0 } scene) return [];
        BoxPending(box);
        var templates = Volatile.Read(ref _templateSnapshot);
        if (templates.Length == 0) return [];
        var matched = new bool[templates.Length];
        var any = false;
        for (var i = 0; i < templates.Length; i++)
        {
            if (kind.MatchesTemplate(templates[i]))
            {
                matched[i] = true;
                any = true;
            }
        }
        if (!any) return [];
        var found = new List<(PlacedRecord P, TemplateData T)>();
        void ScanPart(int part)
        {
            if (!PlacedChunks.TryGetValue(part, out var chunk))
            {
                Sooner.Enqueue(part);
                return;
            }
            if (chunk.Error is not null)
            {
                if (Environment.TickCount64 >= chunk.RetryAt) ScheduleChunkRetry(part);
                throw new InvalidDataException(chunk.Error);
            }
            foreach (var r in chunk.Items)
            {
                if ((uint)r.TemplateIndex >= (uint)matched.Length || !matched[r.TemplateIndex]) continue;
                if (!box.Contains(r.X, r.Y, r.Z)) continue;
                var tpl = templates[r.TemplateIndex];
                if (!kind.MatchesPlacement(tpl, r.LootId)) continue;
                found.Add((r, tpl));
            }
        }
        foreach (var part in BoxParts(scene, box.MinX, box.MinZ, box.MaxX, box.MaxZ)) ScanPart(part);
        ScanPart(scene.Global);
        return found;
    }

    /// <summary>The chest placement of a loot container id near a point: at the point itself (a chest's own position, the usual
    /// question: one chunk), else in its chunk and the ones around it.</summary>
    public static (ScenePlacement P, TemplateData T)? ChestById(uint lootId, WorldPosition near)
    {
        foreach (var radius in (ReadOnlySpan<double>)[2, ChunkSize])
            foreach (var c in ChestsNear(near, radius))
                if (c.P.LootId == lootId) return c;
        return null;
    }

    // An empty answer reads as "no chests here": kiln.log names each mod that got one because it asked too early, once.
    private static void TellEarly()
    {
        if (_placesState != WorldIndexState.Building) return;   // failed: Problems says why
        var mod = QuestsInternals.CurrentMod?.Info.Id ?? "Kiln";
        lock (ToldEarly)
            if (!ToldEarly.Add(mod)) return;
        QuestsInternals.Info($"world progress: {mod} asked for chests before the game's places were read, and got none; they are there once " +
                             "WorldProgress.PlacesReady is true (await WorldProgress.WhenReady())");
    }

    /// <summary>Tests: ends the index's thread and forgets everything it read. No lookup may be running.</summary>
    internal static void Reset()
    {
        Interlocked.Increment(ref _generation);
        _thread?.Join();
        _thread = null;
        _places = null;
        _bosses = null;
        _roots = null;
        _queries = null;
        _scene = null;
        _data = null;
        _placesState = _bossesState = WorldIndexState.NotStarted;
        Templates.Clear();
        lock (TemplateTableLock)
        {
            TemplateIndices.Clear();
            Volatile.Write(ref _templateSnapshot, []);
        }
        ChestChunks.Clear();
        PlacedChunks.Clear();
        RetryingChunks.Clear();
        Sooner.Clear();
        ToldEarly.Clear();
        lock (ProblemList) ProblemList.Clear();
        Data = null;
        Source = new AssetResources();
    }
}

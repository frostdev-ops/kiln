// SPDX-License-Identifier: MIT
// The server stopping while the game's data is still being read on a background thread (33.35): the world progress index and
// the knowledge categories end between two reads, the stop waits for the one read in flight, nothing is reported as failed,
// whoever waits is answered at once, and the next world reads it all. A slow source: one read stands until the test lets it go.
using System.Collections.Concurrent;
using System.Reflection;
using Xunit;

namespace Kiln.QuestTests;

/// <summary>A 4 x 4 scene and four templates; the read named <see cref="Hold"/> stands until <see cref="Go"/> is set.</summary>
internal sealed class SlowWorld : IWorldData
{
    private const int Width = 4, Global = Width * Width;
    private readonly Guid[] _templates = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];

    public volatile string Hold = "";
    public readonly ManualResetEventSlim Reading = new(), Go = new();
    public readonly ConcurrentQueue<string> Reads = new();

    private void Read(string what)
    {
        Reads.Enqueue(what);
        if (what != Hold) return;
        Hold = "";   // once: the next world's build reads through
        Reading.Set();
        Go.Wait(TimeSpan.FromMinutes(1));
    }

    public string Route => "fake";
    public List<QueryRecord> Queries() { Read("queries"); return []; }
    public WorldIndex.SceneInfo? Scene() => new(Guid.Empty, Width, Global, "fake");
    public IEnumerable<Guid> Templates() => _templates;
    public TemplateData? Template(Guid g) { Read($"template {Array.IndexOf(_templates, g)}"); return null; }

    public (Guid[] Templates, List<ScenePlacement> Placements) Chunk(WorldIndex.SceneInfo scene, int part, bool all, Func<Guid, bool>? want, bool withLoot)
    {
        Read($"chunk {part}");
        return ([], []);
    }
}

/// <summary>Sources that are read at once, and a world whose knowledge objects are not there until <see cref="World"/>.</summary>
internal sealed class NoWorldYet : IKnowledgeCategoryInputs
{
    public volatile bool World;
    public readonly ManualResetEventSlim Asked = new();
    public int Reads;

    public void Read(KnowledgeCategoryBuilder build, List<KnowledgeCategorySource> sources, Action<string> step)
    {
        Interlocked.Increment(ref Reads);
        sources.Add(new KnowledgeCategorySource("fake", true, 0, ""));
    }

    public bool Objects(out IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)>? world, out IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)>? player,
        out string? off)
    {
        world = player = null;
        off = null;
        Asked.Set();
        if (!World) return false;
        world = [];
        player = [];
        return true;
    }
}

[Collection("Flame service")]   // WorldIndex, the categories' index and the server's phase are static
public sealed class WorldIndexStopTests : IDisposable
{
    private readonly SlowWorld _world = new();
    private readonly NoWorldYet _inputs = new();
    private readonly ServerPhase _phase = Lifecycle.Phase;

    public WorldIndexStopTests()
    {
        WorldIndex.Reset();
        KnowledgeCategoryIndex.ResetForTests();
        WorldIndex.Source = new MemoryResources();
        WorldIndex.Data = _world;
        Phase(ServerPhase.Running);
    }

    public void Dispose()
    {
        _world.Go.Set();
        _inputs.World = true;   // a read still waiting for a world ends here, so the reset below can wait for it
        Phase(_phase);
        KnowledgeCategoryIndex.Inputs = null;
        KnowledgeCategoryIndex.ResetForTests();
        WorldIndex.Reset();
    }

    private static void Phase(ServerPhase phase) => typeof(Lifecycle).GetProperty(nameof(Lifecycle.Phase))!.GetSetMethod(true)!.Invoke(null, [phase]);

    // as the host does it (Entry.BeginStop, Entry.WorldEvent): the phase first, then the event
    private static void ServerStops()
    {
        Phase(ServerPhase.Stopping);
        Events.Post((ServerStoppingEvent)Activator.CreateInstance(typeof(ServerStoppingEvent), BindingFlags.NonPublic | BindingFlags.Instance,
            null, [1UL, "test"], null)!);
    }

    /// <summary>Stops the server while the read named <paramref name="hold"/> is in flight, which ends 300 ms later: the stop
    /// returns only then.</summary>
    private void StopDuring(string hold)
    {
        Assert.True(_world.Reading.Wait(TimeSpan.FromSeconds(60)), $"no read '{hold}'");
        var ended = false;
        var release = new Thread(() =>
        {
            Thread.Sleep(300);
            ended = true;
            _world.Go.Set();
        }) { IsBackground = true };
        release.Start();
        ServerStops();
        var returned = ended;
        release.Join();
        Assert.True(returned, "the stop returned while a read of the game's data was in flight");
    }

    private void NoReadFollows(string last)
    {
        Thread.Sleep(200);   // the old code goes on reading
        Assert.Equal(last, _world.Reads.Last());
        Assert.Empty(WorldIndex.Problems);
    }

    [Fact]
    public void The_server_stopping_ends_the_boss_scan_between_two_reads()
    {
        _world.Hold = "chunk 2";
        WorldIndex.EnsureStarted();
        bool? waited = null;
        var waiter = new Thread(() => waited = WorldIndex.Wait(bosses: true, TimeSpan.FromMinutes(1))) { IsBackground = true };
        waiter.Start();

        StopDuring("chunk 2");

        Assert.True(waiter.Join(TimeSpan.FromSeconds(10)), "a waiter is still waiting after the stop");
        Assert.False(waited);
        NoReadFollows("chunk 2");
        Assert.Equal(WorldIndexState.Ready, WorldIndex.PlacesState);
        Assert.Equal(WorldIndexState.NotStarted, WorldIndex.BossesState);

        // a lookup on the stopping server starts nothing: the game closes its data next
        Assert.Null(WorldIndex.Bosses);
        Assert.False(WorldIndex.Wait(bosses: true, TimeSpan.FromMinutes(1)));
        NoReadFollows("chunk 2");

        // a player's own world: back to the menu, and the next ask builds it
        Phase(ServerPhase.Idle);
        Assert.True(WorldIndex.Wait(bosses: true, TimeSpan.FromSeconds(60)), string.Join("; ", WorldIndex.Problems));
        Assert.NotNull(WorldIndex.Bosses);
        Assert.Equal(WorldIndexState.Ready, WorldIndex.PlacesState);
    }

    [Fact]
    public void A_stop_inside_a_batch_of_templates_ends_before_the_next_one()
    {
        _world.Hold = "template 1";
        WorldIndex.EnsureStarted();

        StopDuring("template 1");

        NoReadFollows("template 1");
        Assert.Equal(WorldIndexState.NotStarted, WorldIndex.BossesState);
    }

    [Fact]
    public void A_stop_before_the_places_are_listed_leaves_them_for_the_next_world()
    {
        _world.Hold = "queries";
        WorldIndex.EnsureStarted();

        StopDuring("queries");

        NoReadFollows("queries");
        Assert.Equal(WorldIndexState.NotStarted, WorldIndex.PlacesState);
        Assert.False(WorldIndex.Wait(bosses: false, TimeSpan.FromMinutes(1)));
        Phase(ServerPhase.Idle);
        Assert.True(WorldIndex.Wait(bosses: false, TimeSpan.FromSeconds(60)), string.Join("; ", WorldIndex.Problems));
    }

    [Fact]
    public async Task The_server_stopping_ends_the_category_read_and_the_next_ask_reads_again()
    {
        KnowledgeCategoryIndex.Inputs = _inputs;
        KnowledgeCategoryIndex.EnsureStarted();
        var waiting = KnowledgeCategoryIndex.WhenDone(TimeSpan.FromMinutes(1));
        Assert.True(_inputs.Asked.Wait(TimeSpan.FromSeconds(60)));

        ServerStops();
        var report = await waiting.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(KnowledgeCategoryState.Reading, report.State);
        Assert.Contains("the server stopped", report.Reason);
        // an ask on the stopping server starts nothing and is answered at once
        KnowledgeCategoryIndex.EnsureStarted();
        Assert.Equal(KnowledgeCategoryState.Reading, (await KnowledgeCategoryIndex.WhenDone(TimeSpan.FromMinutes(1))).State);
        Assert.Equal(1, _inputs.Reads);

        Phase(ServerPhase.Idle);
        _inputs.World = true;
        KnowledgeCategoryIndex.EnsureStarted();
        Assert.Equal(KnowledgeCategoryState.Ready, (await KnowledgeCategoryIndex.WhenDone(TimeSpan.FromSeconds(60))).State);
        Assert.Equal(2, _inputs.Reads);
    }
}

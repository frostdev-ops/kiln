// SPDX-License-Identifier: MIT
// Fishing offline, over a made-up kiln.fishing table: the layouts the managed records share with kiln_fishing.h, what a catch
// rule hands kiln.fishing, the rules read back, whose rule a dispose may take, and FishCaughtEvent's verdict written back to
// the native record (the asker's example: three fish per catch, boots and treasure as they are). The hook, the rules' sums
// and the held catch are native/services/items/tests/fishing_core_test.cpp.
using Kiln;
using Xunit;

namespace Kiln.ItemsTests;

public sealed unsafe class FishingTests : IDisposable
{
    private sealed class Backend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private sealed class NoTick : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class FakeTable : Fishing.IFishingTable
    {
        public readonly List<FishingNative.RuleEntry> Rules = [];
        public int Subscribed, Unsubscribed;
        private ulong _next = 1;

        public bool Available() => true;

        public int SetRule(ulong owner, in FishingNative.Rule rule, out ulong handle)
        {
            handle = _next++;
            Rules.Add(new FishingNative.RuleEntry { Size = (uint)sizeof(FishingNative.RuleEntry), Handle = handle, Owner = owner, Rule = rule });
            return ItemsNative.Ok;
        }

        public int RemoveRule(ulong handle) => Rules.RemoveAll(r => r.Handle == handle) > 0 ? ItemsNative.Ok : ItemsNative.NotFound;

        public IReadOnlyList<FishingNative.RuleEntry> ListRules() => Rules.ToArray();

        public int Subscribe(delegate* unmanaged[Cdecl]<FishingNative.CatchEvent*, void*, void> fn, out ulong handle)
        {
            Subscribed++;
            handle = 77;
            return ItemsNative.Ok;
        }

        public int Unsubscribe(ulong handle)
        {
            Unsubscribed++;
            return ItemsNative.Ok;
        }
    }

    private readonly FakeTable _table = new();
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly ModContext? _caller = HostAccess.Current;
    private readonly ModContext _a = HostAccess.CreateContext(new ModInfo("mod-a", "mod-a", "1", ""), 11, "");
    private readonly ModContext _b = HostAccess.CreateContext(new ModInfo("mod-b", "mod-b", "1", ""), 22, "");

    public FishingTests()
    {
        Kiln.Backend.Current = new Backend();
        Fishing.Reset();
        Fishing.Table = _table;
        Fishing.CapabilityOn = () => true;
        Fishing.AddTick = (_, _) => new NoTick();
        HostAccess.Current = _a;
    }

    public void Dispose()
    {
        Fishing.Reset();
        Fishing.CapabilityOn = () => Capabilities.Is(Fishing.Capability);
        Fishing.AddTick = (name, step) => ServiceTickAccess.Add(name, step);
        HostAccess.Current = _caller;
        Kiln.Backend.Current = _was;
    }

    [Fact]
    public void The_records_are_the_headers()
    {
        Assert.Equal(32, sizeof(FishingNative.Rule));
        Assert.Equal(56, sizeof(FishingNative.RuleEntry));
        Assert.Equal(48, sizeof(FishingNative.CatchEvent));
        Assert.Equal(sizeof(ServiceHeader) + 12 * sizeof(nint), sizeof(FishingNative.Api));
    }

    [Fact]
    public void A_rule_reaches_kiln_fishing_and_reads_back()
    {
        var set = Fishing.SetCatchRule(new FishingRule(Factor: 3));
        var native = Assert.Single(_table.Rules);
        Assert.Equal((11ul, 1u, 0u, 0u, 3f, 0, -1), (native.Owner, native.Rule.KindMask, native.Rule.Player, native.Rule.ItemId,
            native.Rule.Factor, native.Rule.FlatAdd, native.Rule.OverrideCount));
        Assert.Equal(new FishingRule(Factor: 3), Assert.Single(Fishing.CatchRules()).Rule);

        var one = new FishingRule(Catches: FishingCatches.All, Add: -1, Count: 5, Player: new EntityId(7), Item: new ItemId(9));
        Fishing.SetCatchRule(one);
        Assert.Equal(one, Fishing.CatchRules()[1].Rule);

        set.Dispose();
        set.Dispose();  // twice is once
        Assert.Equal(one, Assert.Single(Fishing.CatchRules()).Rule);
    }

    [Fact]
    public void Only_the_mod_that_set_a_rule_takes_it_away_and_its_unload_does()
    {
        var set = Fishing.SetCatchRule(new FishingRule(Factor: 2));
        HostAccess.Current = _b;
        Assert.Throws<InvalidOperationException>(set.Dispose);
        Assert.Single(_table.Rules);
        HostAccess.Current = _a;
        _a.Retire();
        Assert.Empty(_table.Rules);
    }

    [Fact]
    public void A_rule_that_means_nothing_is_refused()
    {
        Assert.Throws<ArgumentException>(() => Fishing.SetCatchRule(new FishingRule(Factor: -1)));
        Assert.Throws<ArgumentException>(() => Fishing.SetCatchRule(new FishingRule(Factor: double.NaN)));
        Assert.Throws<ArgumentException>(() => Fishing.SetCatchRule(new FishingRule(Count: -1)));
        Assert.Throws<ArgumentException>(() => Fishing.SetCatchRule(new FishingRule(Catches: FishingCatches.None)));
        Assert.Throws<ArgumentException>(() => Fishing.SetCatchRule(new FishingRule(Catches: (FishingCatches)64)));
        Assert.Empty(_table.Rules);
    }

    [Fact]
    public void Three_fish_per_catch_and_boots_and_treasure_as_they_are()
    {
        using var sub = Events.On<FishCaughtEvent>(e =>
        {
            if (e.Kind == FishingCatch.Fish)
                e.Count *= 3;
        });
        foreach (var (kind, expected) in new[] { (FishingCatch.Fish, 3u), (FishingCatch.Boot, 1u), (FishingCatch.Treasure, 1u) })
        {
            var ev = new FishingNative.CatchEvent
            {
                Size = (uint)sizeof(FishingNative.CatchEvent), CatchKind = (uint)kind, Player = 3, ItemId = 9, BaseCount = 1, Count = 1,
            };
            Fishing.Handle(ref ev);
            Assert.Equal((expected, 0u), (ev.Count, ev.Canceled));
        }
    }

    [Fact]
    public void A_handler_reads_the_catch_and_cancels_it()
    {
        FishCaughtEvent? seen = null;
        using var sub = Events.On<FishCaughtEvent>(e =>
        {
            seen = e;
            e.Count = -4;
            e.Cancel();
        });
        var table = new Guid("c08981eb-9f1d-4e68-a8a8-10884ba8fb04");
        var ev = new FishingNative.CatchEvent { Size = 48, CatchKind = 2, Player = 3, ItemId = 9, BaseCount = 1, Count = 2 };
        table.TryWriteBytes(new Span<byte>(ev.SpawnTableGuid, 16));
        Fishing.Handle(ref ev);
        Assert.NotNull(seen);
        Assert.Equal((new EntityId(3), new ItemId(9), FishingCatch.Boot, table, 1), (seen.Player, seen.Item, seen.Kind, seen.SpawnTable, seen.BaseCount));
        Assert.True(((IEntityEvent)seen).Involves(new EntityId(3)));
        Assert.Equal((0u, 1u), (ev.Count, ev.Canceled));
    }

    [Fact]
    public void Kiln_listens_only_while_someone_subscribes()
    {
        Fishing.Sync(1);
        Assert.Equal(0, _table.Subscribed);
        var sub = Events.On<FishCaughtEvent>(_ => { });
        Fishing.Sync(2);
        Fishing.Sync(3);
        Assert.Equal((1, 0), (_table.Subscribed, _table.Unsubscribed));
        sub.Dispose();
        Fishing.Sync(4);
        Assert.Equal((1, 1), (_table.Subscribed, _table.Unsubscribed));
    }
}

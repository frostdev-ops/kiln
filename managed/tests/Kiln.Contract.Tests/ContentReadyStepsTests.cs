// SPDX-License-Identifier: MIT
// join-steps-3336: in a joined player's world kiln.content's ready callbacks go out over several of its steps, and Content.Dispatch
// stops between two of its parts when a step has used its time. The test counts which step ran what, on a fake clock.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class ContentReadyStepsTests : FakeTableTest
{
    private static bool _ready;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(ContentNative.Status* s)
    {
        s->Ready = (byte)(_ready ? 1 : 0);
        s->ReloadPending = 0;
        s->Generation = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakePackMods(NativeStr json) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeLabel(ulong owner, NativeStr label) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeRevert(ulong owner) => 0;

    /// <summary>kiln.content's side of a joined world: a step has 100 ms, and a held callback is called again.</summary>
    private sealed class Steps(Func<long> now) : IContentReadyStep
    {
        public long Started;
        public bool Held;
        public bool Spreading { get; set; }
        public bool Continuing { get; set; }
        public bool OutOfTime => now() - Started >= Content.ReadyTicksOf(100);
        public void Hold() => Held = true;
    }

    private readonly Steps _steps;
    private readonly List<ModContext> _mods = [];
    private readonly List<string> _ran = [];
    private ulong _owner = 1700;
    private long _now = 1_000_000;
    private int _step;

    public ContentReadyStepsTests()
    {
        _ready = false;
        var t = Alloc<ContentNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        t->GetStatus = &FakeStatus;
        t->PackMods = &FakePackMods;
        t->LabelOwner = &FakeLabel;
        t->RevertOwner = &FakeRevert;
        Swap(typeof(Content), "_table", Box(t));
        _steps = new Steps(() => _now) { Spreading = true };
        Content.ReadyTimingClock = () => _now;
        Content.ReadyStep = _steps;
    }

    public override void Dispose()
    {
        Content.ReadyStep = null;
        Content.ReadyTimingClock = null;
        foreach (var mod in _mods) mod.Retire();
        base.Dispose();
    }

    private void Spend(double ms) => _now += Content.ReadyTicksOf(ms);

    private ModContext AddMod(string id)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "/mods/" + id), _owner++, ".");
        _mods.Add(mod);
        return mod;
    }

    private static void As(ModContext mod, Action act)
    {
        var prev = HostAccess.Current;
        HostAccess.Current = mod;
        try { act(); }
        finally { HostAccess.Current = prev; }
    }

    private ModContext Handler(string id, double ms)
    {
        var mod = AddMod(id);
        As(mod, () => Content.OnReady(_ =>
        {
            _ran.Add($"{_step}:{ModContext.CurrentMod?.Info.Id}");
            Spend(ms);
        }));
        return mod;
    }

    /// <summary>One world step's call of Kiln.Content's ready callback. True: it asked for the next step.</summary>
    private bool Step(ulong generation = 1)
    {
        _step++;
        _steps.Started = _now;
        _steps.Held = false;
        Content.Dispatch(generation, reload: false);
        _steps.Continuing = _steps.Held;
        return _steps.Held;
    }

    private void Finish()
    {
        while (Step()) Assert.True(_step < 50, "the round never ends");
    }

    [Fact]
    public void Slow_handlers_go_one_to_a_step_in_load_order_and_the_event_comes_after_the_last()
    {
        Handler("a", 300);
        Handler("b", 300);
        Handler("c", 300);
        var watcher = AddMod("watcher");
        As(watcher, () => Events.On<ContentReadyEvent>(_ => _ran.Add($"{_step}:event")));

        Finish();

        Assert.Equal(["1:a", "2:b", "3:c", "4:event"], _ran);
    }

    [Fact]
    public void Cheap_handlers_stay_in_one_step()
    {
        Handler("a", 5);
        Handler("b", 5);
        Handler("c", 5);

        Assert.False(Step());

        Assert.Equal(["1:a", "1:b", "1:c"], _ran);
    }

    [Fact]
    public void The_data_files_that_took_the_step_leave_the_handlers_to_the_next_one()
    {
        Handler("a", 5);
        void Compile()
        {
            _ran.Add($"{_step}:files");
            Spend(300);
        }
        Content.BeforeReady += Compile;
        try { Finish(); }
        finally { Content.BeforeReady -= Compile; }

        Assert.Equal(["1:files", "2:a"], _ran);
    }

    [Fact]
    public void A_mod_unloaded_between_two_steps_is_not_called()
    {
        Handler("a", 300);
        var b = Handler("b", 300);
        Handler("c", 300);

        Assert.True(Step());
        b.Retire();
        Finish();

        Assert.Equal(["1:a", "2:c"], _ran);
    }

    [Fact]
    public void A_world_that_ends_between_two_steps_drops_the_rest_and_the_next_one_starts_over()
    {
        Handler("a", 300);
        Handler("b", 300);

        Assert.True(Step());
        _steps.Continuing = false;  // the world went: kiln.content's world_reset forgets the held callback
        Finish();

        Assert.Equal(["1:a", "2:a", "3:b"], _ran);
    }

    [Fact]
    public void A_handler_added_while_the_others_go_out_runs_once_after_them()
    {
        Handler("a", 300);
        Handler("b", 300);
        Assert.True(Step());

        var late = Handler("late", 5);  // loaded between two steps: Content.Ready still says no
        Run(late);
        Assert.Equal(["1:a"], _ran);
        Finish();
        Assert.Equal(["1:a", "2:b"], _ran);
        _steps.Spreading = false;
        _ready = true;
        Run(late);
        Run(late);

        Assert.Equal(["1:a", "2:b", "2:late"], _ran);
    }

    [Fact]
    public void A_server_world_runs_every_handler_in_its_one_call()
    {
        _steps.Spreading = false;
        Handler("a", 3000);
        Handler("b", 3000);

        Assert.False(Step());

        Assert.Equal(["1:a", "1:b"], _ran);
    }

    /// <summary>One step's scheduled work of <paramref name="mod"/> (what was queued before it began), as the host runs it.</summary>
    private static void Run(ModContext mod)
    {
        Action[] work;
        lock (mod.PendingLock)
        {
            work = mod.Pending.ToArray();
            mod.Pending.Clear();
        }
        As(mod, () =>
        {
            foreach (var w in work) w();
        });
    }
}

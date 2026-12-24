// SPDX-License-Identifier: MIT
// EntityHurtEvent.IsRepeat (0.2.0-dev.33.31): the game counts a target as hit only when it applies the hit, so a blow a handler
// cancels is offered again in each step it lasts (native kiln.combat holds it anew each time). The batches here are kiln.combat's;
// that the game really offers it again is its own behaviour.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class CombatRepeatTests : FakeTableTest
{
    private const uint Target = 300, Other = 301, God = 302;

    private static nint _listener;
    private static uint _impact = 0x01000000;  // each test its own impacts: what Kiln remembers outlives a test

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetListener(delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint> fn, void* user)
    {
        _listener = (nint)fn;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(CombatNative.Status* s)
    {
        s->Health = s->Hits = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRelease(ulong owner) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte FakeInvulnerable(uint e) => (byte)(e == God ? 1 : 0);

    public CombatRepeatTests()
    {
        _listener = 0;
        var t = Alloc<CombatNative.TableV3>();
        t->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(CombatNative.TableV3), Version = 1 };
        t->V2.V1.SetListener = &FakeSetListener;
        t->V2.V1.GetStatus = &FakeStatus;
        t->V2.V1.ReleaseOwner = &FakeRelease;
        t->V2.V1.Invulnerable = &FakeInvulnerable;
        Swap(typeof(Combat), "_listening", 0);
        Serve("kiln.combat", (CombatNative.Table*)t, typeof(CombatNative), "_t");
    }

    public override void Dispose()
    {
        Mod.Retire();
        base.Dispose();
    }

    private static CombatNative.Event Blow(uint impact, uint target = Target, ulong id = 1) => new()
    {
        Size = (uint)sizeof(CombatNative.Event),
        Kind = CombatNative.Hurt,
        Id = id,
        Target = target,
        Part = target,
        Attacker = 1,
        Source = 2,
        Amount = 10,
        HealthBefore = 100,
        HealthMax = 100,
        ImpactId = impact,
    };

    private void Batch(params CombatNative.Event[] events)
    {
        Assert.True(Combat.EnsureListener());
        fixed (CombatNative.Event* p = events)
            ((delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint>)_listener)(p, (uint)events.Length, null);
    }

    private static uint NextImpact() => ++_impact;

    [Fact]
    public void A_canceled_blow_offered_again_is_a_repeat()
    {
        var seen = new List<bool>();
        using var on = Events.On<EntityHurtEvent>(e =>
        {
            seen.Add(e.IsRepeat);
            e.Cancel();
        });
        var bite = NextImpact();
        for (var step = 0; step < 4; step++) Batch(Blow(bite));
        Assert.Equal([false, true, true, true], seen);
    }

    [Fact]
    public void So_is_one_taken_to_0_and_two_offers_in_one_step()
    {
        var seen = new List<bool>();
        using var on = Events.On<EntityHurtEvent>(e =>
        {
            seen.Add(e.IsRepeat);
            e.Amount = 0;
        });
        var bite = NextImpact();
        Batch(Blow(bite), Blow(bite, id: 2));
        Batch(Blow(bite));
        Assert.Equal([false, true, true], seen);
    }

    [Fact]
    public void A_blow_that_lands_is_not_one_and_ends_the_memory()
    {
        var seen = new List<bool>();
        var cancel = false;
        using var on = Events.On<EntityHurtEvent>(e =>
        {
            seen.Add(e.IsRepeat);
            if (cancel) e.Cancel();
        });
        var landed = NextImpact();
        Batch(Blow(landed));
        Batch(Blow(landed));
        // refused once, then let through: the second offer was a repeat; what comes after a landed one is a new blow
        var bite = NextImpact();
        cancel = true;
        Batch(Blow(bite));
        cancel = false;
        Batch(Blow(bite));
        Batch(Blow(bite));
        Assert.Equal([false, false, false, true, false], seen);
    }

    [Fact]
    public void Another_target_another_impact_and_no_impact_are_first_offers()
    {
        var seen = new List<bool>();
        using var on = Events.On<EntityHurtEvent>(e =>
        {
            seen.Add(e.IsRepeat);
            e.Cancel();
        });
        var bite = NextImpact();
        Batch(Blow(bite));
        Batch(Blow(bite, Other), Blow(NextImpact()), Blow(0), Blow(0));
        Assert.Equal([false, false, false, false, false], seen);
    }

    [Fact]
    public void A_blow_not_offered_for_a_while_is_forgotten()
    {
        var seen = new List<bool>();
        using var on = Events.On<EntityHurtEvent>(e =>
        {
            seen.Add(e.IsRepeat);
            e.Cancel();
        });
        var bite = NextImpact();
        Batch(Blow(bite));
        for (var i = 1; i < Combat.RepeatMemorySteps; i++) Batch();
        Batch(Blow(bite));  // the last step it is still known: offered RepeatMemorySteps steps after the one before
        for (var i = 0; i < Combat.RepeatMemorySteps; i++) Batch();
        Batch(Blow(bite));
        Assert.Equal([false, true, false], seen);
    }

    [Fact]
    public void A_tick_on_a_timer_is_a_new_blow()
    {
        // damage over time in the game's programs: one impact strikes its target again every 90 to 1000 ms with no hit filter
        // (program 433ed73d waits 90 ms, 462c2dad 144 ms). At 60 steps a second 90 ms are 6 steps, at 20 still more than 2
        var seen = new List<bool>();
        using var on = Events.On<EntityHurtEvent>(e =>
        {
            seen.Add(e.IsRepeat);
            e.Cancel();
        });
        var tick = NextImpact();
        for (var strike = 0; strike < 3; strike++)
        {
            Batch(Blow(tick));
            for (var i = 0; i < 5; i++) Batch();
        }
        Assert.Equal([false, false, false], seen);
    }

    [Fact]
    public void God_mode_refuses_a_blow_as_a_handler_does()
    {
        var seen = new List<bool>();
        using var on = Events.On<EntityHurtEvent>(e => seen.Add(e.IsRepeat));
        var bite = NextImpact();
        Batch(Blow(bite, God));
        Batch(Blow(bite, God));
        Assert.Equal([false, true], seen);
    }
}

// SPDX-License-Identifier: MIT
// Combat.DamageOfKind (0.2.0-dev.33.23, sailia's ask for More Spells): the game's own hit through Kiln.Abilities' typed hit
// program, not kiln.combat's true damage. What the call asks the program for, how its task follows the hit's damaged event, the options
// it refuses, and the program's damage setup. The game's answers (resistances, the typed number) are the lab's
// (mods/tests/maxhealth-share-test).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class CombatTypedHitTests : FakeTableTest
{
    private const uint Player = 1, Wolf = 17887, Other = 17888, WeakSpot = 17889, Impact = 18001, Elsewhere = 18002;
    private const uint ProgramId = 0x8aa273cd;  // FNV-1a of the typed hit program's GUID (tools/impact)

    private static nint _listener;
    private static uint _pushedInterest;
    private static int _trueHits;
    private static readonly List<TypedHitRequest> Asked = [];
    private static bool _blocked;  // what the fake program's wasBlocked reads

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetListener(delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint> fn, void* user)
    {
        _listener = (nint)fn;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeHoldFilter(uint* ids, uint count, uint interest)
    {
        _pushedInterest = interest;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGetHealth(uint e, CombatNative.Health* h)
    {
        if (e == Other) return 3;  // no health: not a creature
        h->Current = 400;
        h->Max = 400;
        h->HasActor = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDamage(ulong owner, CombatNative.DamageRequest* r, ulong* id)
    {
        _trueHits++;
        *id = (ulong)_trueHits;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeHitStatus(ulong id, CombatNative.HitStatus* s)
    {
        s->State = 2;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(CombatNative.Status* s)
    {
        s->Health = s->Hits = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeIds(uint kind, CombatNative.AttributeIds* ids) => 3;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRelease(ulong owner) => 0;

    public CombatTypedHitTests()
    {
        _listener = 0;
        _pushedInterest = 0;
        _trueHits = 0;
        Asked.Clear();
        _blocked = false;
        var t = Alloc<CombatNative.TableV3>();
        t->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(CombatNative.TableV3), Version = 1 };
        t->V2.V1.SetListener = &FakeSetListener;
        t->V2.V1.GetHealth = &FakeGetHealth;
        t->V2.V1.Damage = &FakeDamage;
        t->V2.V1.HitStatus = &FakeHitStatus;
        t->V2.V1.GetStatus = &FakeStatus;
        t->V2.V1.ReleaseOwner = &FakeRelease;
        t->V2.AttributeIdsFn = &FakeIds;
        t->HoldFilter = &FakeHoldFilter;
        Swap(typeof(Combat), "_listening", 0);
        Swap(typeof(Combat), "_gemDamagedInterest", false);  // a gem test's tracking would ask for damaged events too
        Swap(typeof(Combat), nameof(Combat.TypedHitRunner), (Func<TypedHitRequest, (EntityId, uint, Func<TypedHitRead>?)>)(r =>
        {
            Asked.Add(r);
            return (new EntityId(Impact), ProgramId, () => new TypedHitRead(ImpactIdOf(0), _blocked));
        }));
        Serve("kiln.combat", (CombatNative.Table*)t, typeof(CombatNative), "_t");
    }

    public override void Dispose()
    {
        Mod.Retire();
        base.Dispose();
    }

    private static CombatNative.Event Damaged(uint target, uint source, int before, int after, uint part = 0, uint program = 0) => new()
    {
        Size = (uint)sizeof(CombatNative.Event),
        Kind = CombatNative.Damaged,
        Target = target,
        Part = part != 0 ? part : target,
        Attacker = Player,
        Source = source,
        Amount = before - after,
        HealthBefore = before,
        HealthAfter = after,
        HealthMax = 400,
        ProgramId = program,
    };

    /// <summary>One Pre's batch through the listener; its answer is the interest for the next.</summary>
    private static uint Batch(params CombatNative.Event[] events)
    {
        fixed (CombatNative.Event* p = events)
            return ((delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint>)_listener)(p, (uint)events.Length, null);
    }

    /// <summary>A finished hit's result (the task completes inside the listener's batch).</summary>
    private static HitResult Done(Task<HitResult> task)
    {
        Assert.True(task.IsCompletedSuccessfully, task.Status.ToString());
        return task.GetAwaiter().GetResult();
    }

    private static readonly HashSet<uint> BlockedHits = [];  // RunnerWithImpactIds: the hits (1, 2, ..) whose wasBlocked reads true

    private static uint ImpactIdOf(uint hit) => 0x05000100 + hit;

    /// <summary>A runner whose hits are told apart as in the game: each its own entity and impact id.</summary>
    private void RunnerWithImpactIds()
    {
        BlockedHits.Clear();
        var n = 0u;
        Swap(typeof(Combat), nameof(Combat.TypedHitRunner), (Func<TypedHitRequest, (EntityId, uint, Func<TypedHitRead>?)>)(r =>
        {
            Asked.Add(r);
            var hit = ++n;
            return (new EntityId(Impact + hit * 10), ProgramId, () => new TypedHitRead(ImpactIdOf(hit), BlockedHits.Contains(hit)));
        }));
    }

    private static readonly uint DamagedBit = CombatNative.Mask(CombatNative.Damaged);

    [Fact]
    public void A_typed_hit_asks_Kilns_program_for_the_kind_and_not_kiln_combats_true_damage()
    {
        _ = Combat.DamageOfKind(new EntityId(Wolf), 20, DamageType.Poison, new EntityId(Player),
            new DamageOptions { Reaction = HitReaction.Light, PushBack = 2 });
        var r = Assert.Single(Asked);
        Assert.Equal(new TypedHitRequest(new EntityId(Wolf), new EntityId(Player), DamageType.Poison, 20, HitReaction.Light, 2), r);
        Assert.Equal(0, _trueHits);
        // the hit without a kind is kiln.combat's true damage as before
        _ = Combat.Damage(new EntityId(Wolf), 20, new EntityId(Player));
        Assert.Equal(1, _trueHits);
        Assert.Single(Asked);
    }

    [Fact]
    public void Its_task_completes_with_the_hits_damaged_event()
    {
        var task = Combat.DamageOfKind(new EntityId(Wolf), 20, DamageType.Poison, new EntityId(Player));
        // kiln.combat was told at once to report damaged events (the hold filter's push), and the listener keeps asking
        Assert.NotEqual(0u, _pushedInterest & DamagedBit);
        Assert.NotEqual(0u, Batch() & DamagedBit);
        Assert.False(task.IsCompleted);
        // events that are not this hit: another target, another source, a weak spot's own event of the right hit
        Batch(Damaged(Player, Impact, 100, 90), Damaged(Wolf, Elsewhere, 400, 380), Damaged(WeakSpot, Impact, 50, 40, part: Wolf));
        Assert.False(task.IsCompleted);
        // the creature's event, its source the program's impact entity: 20 poison through a 0.5 resistance took 10; nothing waits
        // after it, so the batch's answer no longer asks for damaged events
        Assert.Equal(0u, Batch(Damaged(Wolf, Impact, 400, 390)) & DamagedBit);
        var r = Done(task);
        Assert.Equal((HitState.Applied, 20, 400, 390, false), (r.State, r.Amount, r.HealthBefore, r.HealthAfter, r.KillingBlow));
        Assert.Equal(new EntityId(Wolf), r.Target);
    }

    [Fact]
    public void Two_typed_hits_on_one_target_each_take_their_own_event()
    {
        // review 33.23: the program id is the same for every typed hit, so it matched the first waiting hit on the target whatever the
        // event's source; the hit's own impact entity goes first
        var n = 0u;
        Swap(typeof(Combat), nameof(Combat.TypedHitRunner), (Func<TypedHitRequest, (EntityId, uint, Func<TypedHitRead>?)>)(r =>
        {
            Asked.Add(r);
            n++;
            return (new EntityId(Impact + n * 10), ProgramId, null);
        }));
        var first = Combat.DamageOfKind(new EntityId(Wolf), 20, DamageType.Poison, new EntityId(Player));
        var second = Combat.DamageOfKind(new EntityId(Wolf), 60, DamageType.Poison, new EntityId(Player));
        // the game concluded the second hit first
        Batch(Damaged(Wolf, Impact + 20, 400, 340, program: ProgramId), Damaged(Wolf, Impact + 10, 340, 320, program: ProgramId));
        var a = Done(first);
        var b = Done(second);
        Assert.Equal((20, 340, 320), (a.Amount, a.HealthBefore, a.HealthAfter));
        Assert.Equal((60, 400, 340), (b.Amount, b.HealthBefore, b.HealthAfter));
        // an event that names only the program (no source) still answers the one left waiting
        var third = Combat.DamageOfKind(new EntityId(Wolf), 5, DamageType.Fire, new EntityId(Player));
        Batch(Damaged(Wolf, Player, 320, 316, program: ProgramId));
        Assert.Equal((320, 316), (Done(third).HealthBefore, Done(third).HealthAfter));
    }

    [Fact]
    public void The_program_id_answers_too_and_a_kill_is_a_killing_blow()
    {
        var task = Combat.DamageOfKind(new EntityId(Wolf), 500, DamageType.Fire, new EntityId(Player));
        Batch(Damaged(Wolf, Player, 300, 0, program: ProgramId));
        var r = Done(task);
        Assert.True(r.Applied);
        Assert.True(r.KillingBlow);
    }

    [Fact]
    public void A_hit_that_changed_no_health_is_dropped_after_its_wait()
    {
        var task = Combat.DamageOfKind(new EntityId(Wolf), 5, DamageType.Ice, new EntityId(Player));
        for (var i = 0; i < Combat.TypedHitSteps - 1; i++) Batch();
        Assert.False(task.IsCompleted);
        Batch();
        var r = Done(task);
        Assert.Equal(HitState.Dropped, r.State);
        Assert.Equal((400, 400), (r.HealthBefore, r.HealthAfter));
        Assert.Equal(0u, Batch() & DamagedBit);
    }

    [Fact]
    public void A_target_without_health_is_dropped_and_nothing_runs()
    {
        var r = Done(Combat.DamageOfKind(new EntityId(Other), 5, DamageType.Poison, new EntityId(Player)));
        Assert.Equal(HitState.Dropped, r.State);
        Assert.Empty(Asked);
    }

    [Fact]
    public void Wrong_arguments_and_options_are_refused_before_anything_runs()
    {
        var wolf = new EntityId(Wolf);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = Combat.DamageOfKind(wolf, 0, DamageType.Poison); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = Combat.DamageOfKind(wolf, -3, DamageType.Poison); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = Combat.DamageOfKind(wolf, 5, (DamageType)13); });
        var e = Assert.Throws<ArgumentException>(() => { _ = Combat.DamageOfKind(wolf, 5, DamageType.Poison, options: new DamageOptions { Silent = true, Source = new EntityId(Impact) }); });
        Assert.Contains("Silent, Source", e.Message);
        Assert.Throws<ArgumentException>(() => { _ = Combat.DamageOfKind(wolf, 5, DamageType.Poison, options: new DamageOptions { NoCredit = true }); });
        Assert.Throws<ArgumentException>(() => { _ = Combat.DamageOfKind(wolf, 5, DamageType.Poison, options: new DamageOptions { ForceInterrupt = true }); });
        Assert.Throws<ArgumentException>(() => { _ = Combat.DamageOfKind(wolf, 5, DamageType.Poison, options: new DamageOptions { Aggro = 2 }); });
        Assert.Null(Combat.TypedRefusal(new DamageOptions { Reaction = HitReaction.Heavy, PushBack = 3, AsGameHit = true }));
        Assert.Empty(Asked);
    }

    [Fact]
    public void A_program_that_cannot_run_leaves_nothing_waiting()
    {
        Swap(typeof(Combat), nameof(Combat.TypedHitRunner), (Func<TypedHitRequest, (EntityId, uint, Func<TypedHitRead>?)>)(_ =>
            throw new InvalidOperationException("the game's ImpactRegistry is not loaded yet")));
        Assert.Throws<InvalidOperationException>(() => { _ = Combat.DamageOfKind(new EntityId(Wolf), 5, DamageType.Poison); });
        Assert.Equal(0u, Batch() & DamagedBit);
        Swap(typeof(Combat), nameof(Combat.TypedHitRunner), null);
        Assert.Throws<KilnUnavailableException>(() => { _ = Combat.DamageOfKind(new EntityId(Wolf), 5, DamageType.Poison); });
    }

    [Fact]
    public void Blockable_says_what_the_programs_guard_inputs_get()
    {
        (int, bool, bool) Guard(bool? blockable)
        {
            var c = TypedHits.Configs(new TypedHitRequest(new EntityId(Wolf), new EntityId(Player), DamageType.Blunt, 12, HitReaction.None, 0, blockable));
            return ((int)c[TypedHits.CategoryVariable], (bool)c[TypedHits.CanBeBlockedVariable], (bool)c[TypedHits.StandInVariable]);
        }

        // unset: what unconnected inputs gave before (category Other, a guard counts), struck by the attacker itself
        Assert.Equal(((int)AttackCategories.Other, true, false), Guard(null));
        Assert.Equal(((int)AttackCategories.Other, false, false), Guard(false));
        // a blockable hit is a melee blow, struck by the program's own entity
        Assert.Equal(((int)AttackCategories.Melee, true, true), Guard(true));
    }

    [Fact]
    public void A_blockable_hit_runs_where_the_blow_comes_from()
    {
        var target = new WorldPosition(10, 2, 10);
        var attacker = new WorldPosition(13, 2, 10);
        var tail = new WorldPosition(7, 5, 10);
        WorldPosition? Position(EntityId e) => e == new EntityId(Player) ? attacker : null;
        TypedHitRequest Hit(bool? blockable, WorldPosition? from, uint by = Player) =>
            new(new EntityId(Wolf), new EntityId(by), DamageType.Blunt, 12, HitReaction.None, 0, blockable, from);

        foreach (var (hit, at) in new[]
        {
            (Hit(null, null), target), (Hit(false, null), target), (Hit(true, null), attacker), (Hit(true, tail), tail), (Hit(true, tail, by: 0), tail),
            (Hit(true, tail, by: Other), tail),
        })
            Assert.Equal((hit, at), TypedHits.Place(hit, target, Position));
        // an attacker that is gone (it died with its blow on the way) has no direction: the hit still runs, and no guard counts
        Assert.Equal((Hit(false, null, by: Other), target), TypedHits.Place(Hit(true, null, by: Other), target, Position));
    }

    [Fact]
    public void The_request_carries_Blockable_and_the_place()
    {
        var tail = new WorldPosition(7, 5, 10);
        _ = Combat.DamageOfKind(new EntityId(Wolf), 20, DamageType.Blunt, options: new DamageOptions { Blockable = true, BlockFrom = tail });
        var r = Assert.Single(Asked);
        Assert.Equal((true, (WorldPosition?)tail, EntityId.None), (r.Blockable, r.From, r.Attacker));
    }

    [Fact]
    public void A_hit_the_guard_took_is_Applied_and_Blocked_with_the_health_unchanged()
    {
        var task = Combat.DamageOfKind(new EntityId(Wolf), 20, DamageType.Blunt, new EntityId(Player), new DamageOptions { Blockable = true });
        Batch();
        Assert.False(task.IsCompleted);
        _blocked = true;  // the program ran: the game's guard took the hit, and no damaged event follows
        Assert.Equal(0u, Batch() & DamagedBit);  // answered: nothing waits any more
        var r = Done(task);
        Assert.Equal((HitState.Applied, 20, 400, 400, false), (r.State, r.Amount, r.HealthBefore, r.HealthAfter, r.KillingBlow));
        Assert.True(r.Blocked);
        Assert.Equal(HitFlags.Blocked, r.Flags);
        Assert.Contains("(blocked)", r.ToString());
    }

    [Fact]
    public void A_hit_that_landed_has_its_damaged_events_flags()
    {
        var crit = Combat.DamageOfKind(new EntityId(Wolf), 20, DamageType.Blunt, new EntityId(Player));
        var hit = Damaged(Wolf, Impact, 390, 360);
        hit.HitFlags = (uint)HitFlags.Crit;
        Batch(hit);
        Assert.Equal((HitFlags.Crit, false), (Done(crit).Flags, Done(crit).Blocked));
    }

    [Fact]
    public void A_blocked_and_a_landed_hit_on_one_target_keep_their_own_answers()
    {
        // one attacker, one target, one program: the event's Source is the attacker (the game's hierarchy parent), so only the impact
        // id tells the two hits apart. The first is blocked, the second lands: its event is not the first one's answer.
        RunnerWithImpactIds();
        var blockable = new DamageOptions { Blockable = true };
        var first = Combat.DamageOfKind(new EntityId(Wolf), 20, DamageType.Blunt, new EntityId(Player), blockable);
        var second = Combat.DamageOfKind(new EntityId(Wolf), 60, DamageType.Blunt, new EntityId(Player), blockable);
        BlockedHits.Add(1);
        var landed = Damaged(Wolf, Player, 400, 340, program: ProgramId);
        landed.ImpactId = ImpactIdOf(2);
        Batch(landed);
        var (a, b) = (Done(first), Done(second));
        Assert.Equal((HitState.Applied, 20, 400, 400, true), (a.State, a.Amount, a.HealthBefore, a.HealthAfter, a.Blocked));
        Assert.Equal((HitState.Applied, 60, 400, 340, false), (b.State, b.Amount, b.HealthBefore, b.HealthAfter, b.Blocked));
    }

    [Fact]
    public void A_later_hit_that_got_the_entity_id_of_an_ended_one_does_not_answer_for_it()
    {
        // the first hit's entity is gone after its second, and a new hit's entity can have its id before the first one is Dropped
        var read = new TypedHitRead(ImpactIdOf(1), false);
        Swap(typeof(Combat), nameof(Combat.TypedHitRunner), (Func<TypedHitRequest, (EntityId, uint, Func<TypedHitRead>?)>)(_ =>
            (new EntityId(Impact), ProgramId, () => read)));
        var task = Combat.DamageOfKind(new EntityId(Wolf), 20, DamageType.Blunt, new EntityId(Player), new DamageOptions { Blockable = true });
        Batch();
        read = default;  // gone
        Batch();
        read = new TypedHitRead(ImpactIdOf(2), true);
        Batch();
        Assert.False(task.IsCompleted);
        var other = Damaged(Wolf, Player, 400, 380, program: ProgramId);
        other.ImpactId = ImpactIdOf(2);
        Batch(other);
        Assert.False(task.IsCompleted);
    }

    [Fact]
    public void A_blocked_hit_that_did_not_ask_for_a_guard_stays_Dropped_and_says_blocked()
    {
        // a hit without Blockable could be blocked before 33.31 too and was Dropped: a mod that heals by what was Applied keeps its meaning
        var task = Combat.DamageOfKind(new EntityId(Wolf), 20, DamageType.Blunt, new EntityId(Player));
        _blocked = true;
        Batch();
        var r = Done(task);
        Assert.Equal((HitState.Dropped, 400, 400, true), (r.State, r.HealthBefore, r.HealthAfter, r.Blocked));
        Assert.Contains("guard", r.Reason);
    }

    [Fact]
    public void Wrong_guard_options_are_refused_before_anything_runs()
    {
        var wolf = new EntityId(Wolf);
        var from = new WorldPosition(1, 2, 3);
        foreach (var blockable in new bool?[] { null, false })
        {
            var only = Assert.Throws<ArgumentException>(() => { _ = Combat.DamageOfKind(wolf, 5, DamageType.Blunt, new EntityId(Player), new DamageOptions { Blockable = blockable, BlockFrom = from }); });
            Assert.Contains("Blockable = true", only.Message);
        }
        var nowhere = Assert.Throws<ArgumentException>(() => { _ = Combat.DamageOfKind(wolf, 5, DamageType.Blunt, options: new DamageOptions { Blockable = true }); });
        Assert.Contains("BlockFrom", nowhere.Message);
        Assert.Empty(Asked);
        // a hit without a damage kind passes no guard check of the game's: said, not ignored
        foreach (var o in new[] { new DamageOptions { Blockable = true }, new DamageOptions { BlockFrom = from } })
        {
            var e = Assert.Throws<ArgumentException>(() => { _ = Combat.Damage(wolf, 5, new EntityId(Player), o); });
            Assert.Contains("DamageOfKind", e.Message);
            Assert.Throws<ArgumentException>(() => { _ = Combat.Kill(wolf, new EntityId(Player), o); });
        }
        Assert.Equal(0, _trueHits);
        _ = Combat.Damage(wolf, 5, new EntityId(Player), new DamageOptions { Blockable = false });  // true damage is never blocked
        Assert.Equal(1, _trueHits);
    }

    [Fact]
    public void The_programs_damage_setup_has_the_amount_in_its_kinds_place_only()
    {
        foreach (var type in DamageTypes.All)
        {
            var bytes = TypedHits.Setup(type, 37).ToBytes();
            var i = (int)type;  // the game's order: 9 floats (cut .. poison), then 4 whole numbers (wood .. explosion)
            for (var k = 0; k < 13; k++)
            {
                var v = k < 9 ? BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(k * 4)) : BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(k * 4));
                Assert.Equal(k == i ? 37f : 0f, v);
            }
        }
        var c = TypedHits.Configs(new TypedHitRequest(new EntityId(Wolf), new EntityId(Player), DamageType.Poison, 12, HitReaction.Medium, 1));
        Assert.Equal(new EntityId(Wolf), c[TypedHits.TargetVariable]);
        Assert.Equal(12f, ((DamageSetup)c[TypedHits.DamageVariable]).Poison);
        Assert.Equal(3, c[TypedHits.ReactionVariable]);
        Assert.Equal(1, c[TypedHits.PushBackVariable]);
        Assert.Equal(new Guid("6b696c6e-7479-7064-8000-000000000001"), TypedHits.Program);
    }
}

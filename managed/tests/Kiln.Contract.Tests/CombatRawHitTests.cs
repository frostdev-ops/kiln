// SPDX-License-Identifier: MIT
// Combat.RawHit (0.2.0-dev.33.31, for Harvesting.HitWith): a creature's or nobody's felling blow reaches kiln.combat for
// a resource node that has no Health yet, as a game hit, under an id of the player range that no player ever has; and a
// mod's events name the creature (or nobody), never that id. What the game then does is static reading
// (docs/re/combat.md "Resource nodes and harvest hits") until a server lab.
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class CombatRawHitTests : FakeTableTest
{
    private const uint Tree = 40021, Dragon = 41000;

    private static readonly List<CombatNative.DamageRequest> Sent = [];
    private static bool _hits;
    private static nint _listener;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FakeSetListener(delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint> fn, void* user)
    {
        _listener = (nint)fn;
        return 0;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FakeGetHealth(uint e, CombatNative.Health* h) => 3;  // a node has none before its first hit

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FakeDamage(ulong owner, CombatNative.DamageRequest* r, ulong* id)
    {
        Sent.Add(*r);
        *id = (ulong)Sent.Count;
        return 0;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FakeStatus(CombatNative.Status* s)
    {
        s->Health = 1;
        s->Hits = _hits ? (byte)1 : (byte)0;
        return 0;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FakeRelease(ulong owner) => 0;

    public CombatRawHitTests()
    {
        Sent.Clear();
        _hits = true;
        _listener = 0;
        var t = Alloc<CombatNative.TableV3>();
        t->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(CombatNative.TableV3), Version = 1 };
        t->V2.V1.SetListener = &FakeSetListener;
        t->V2.V1.GetHealth = &FakeGetHealth;
        t->V2.V1.Damage = &FakeDamage;
        t->V2.V1.GetStatus = &FakeStatus;
        t->V2.V1.ReleaseOwner = &FakeRelease;
        Swap(typeof(Combat), "_listening", 0);
        Serve("kiln.combat", (CombatNative.Table*)t, typeof(CombatNative), "_t");
    }

    public override void Dispose()
    {
        Mod.Retire();
        base.Dispose();
    }

    [Fact]
    public void A_felling_blow_reaches_kiln_combat_for_a_node_with_no_health_yet()
    {
        Assert.Null(Combat.RawHit(new EntityId(Tree), new EntityId(Dragon), 1_000_000));
        var r = Assert.Single(Sent);
        Assert.Equal((Tree, Combat.NoPlayer.Value, Dragon, 1_000_000, CombatNative.DamageAsGameHit), (r.Target, r.Attacker, r.Source, r.Amount, r.Flags));
        // the public call keeps its rule: no health, no hit
        var dropped = Combat.Damage(new EntityId(Tree), 10, new EntityId(Dragon));
        Assert.Equal(HitState.Dropped, dropped.GetAwaiter().GetResult().State);
        Assert.Single(Sent);
    }

    [Fact]
    public void Nobodys_blow_has_no_creature_either()
    {
        Assert.Null(Combat.RawHit(new EntityId(Tree), EntityId.None, 1_000_000));
        var r = Assert.Single(Sent);
        Assert.Equal((Combat.NoPlayer.Value, Combat.NoPlayer.Value), (r.Attacker, r.Source));
    }

    [Fact]
    public void The_id_is_in_the_games_player_range_and_never_a_players()
    {
        // the node program counts a killing blow for 1..1023; a player's entity is (handle & 0x3f) + 1; others start at 1024
        Assert.True(Combat.NoPlayer.IsPlayer);
        Assert.True(Combat.NoPlayer.Value is > 0x3f + 1 and < 1024);
    }

    private static CombatNative.Event Event(uint kind, uint attacker, uint source, ulong id) => new()
    {
        Size = (uint)sizeof(CombatNative.Event),
        Kind = kind,
        Id = id,
        Target = Tree,
        Part = Tree,
        Attacker = attacker,
        Source = source,
        Amount = 150,
        HealthBefore = 150,
        HealthMax = 150,
    };

    [Fact]
    public void Mods_see_the_creature_or_nobody_as_the_attacker_and_no_player_as_the_owner()
    {
        var hurt = new List<EntityHurtEvent>();
        var damaged = new List<EntityDamagedEvent>();
        var died = new List<EntityDeathEvent>();
        using var a = Events.On<EntityHurtEvent>(hurt.Add);
        using var b = Events.On<EntityDamagedEvent>(damaged.Add);
        using var c = Events.On<EntityDeathEvent>(died.Add);
        Assert.True(Combat.EnsureListener());
        var nobody = Combat.NoPlayer.Value;
        CombatNative.Event[] events =
        [
            Event(CombatNative.Hurt, nobody, Dragon, 1), Event(CombatNative.Hurt, nobody, nobody, 2), Event(CombatNative.Hurt, 7, 7, 3),
            Event(CombatNative.Damaged, nobody, Dragon, 4), Event(CombatNative.Damaged, nobody, nobody, 5),
            Event(CombatNative.Died, nobody, Dragon, 6), Event(CombatNative.Died, nobody, nobody, 7),
        ];
        fixed (CombatNative.Event* p = events)
            ((delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint>)_listener)(p, (uint)events.Length, null);

        EntityId dragon = new(Dragon), player = new(7), none = EntityId.None;
        Assert.Equal(new[] { (dragon, dragon, none), (none, none, none), (player, player, player) },
            hurt.Select(e => (e.Attacker, e.Source, e.OwnerPlayer)));
        Assert.Equal(new[] { (dragon, dragon, none), (none, none, none) }, damaged.Select(e => (e.Attacker, e.Source, e.OwnerPlayer)));
        Assert.Equal(new[] { dragon, none }, died.Select(e => e.Killer));
    }

    [Fact]
    public void Without_hits_on_this_build_nothing_is_sent_and_it_says_so()
    {
        _hits = false;
        Assert.Contains("kiln.combat", Combat.RawHit(new EntityId(Tree), EntityId.None, 1));
        Assert.Empty(Sent);
    }
}

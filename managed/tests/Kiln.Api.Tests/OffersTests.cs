// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Api.Tests;

/// <summary>A world of entities with component sets; changes apply at <see cref="EndStep"/>, as the engine's are.</summary>
internal sealed class FakeOfferWorld : IOfferWorld
{
    public readonly Dictionary<uint, Dictionary<uint, byte[]>> Entities = new();
    public readonly HashSet<uint> Players = [];
    public readonly Dictionary<uint, WorldPosition> Positions = [];
    public readonly Dictionary<uint, ulong> Serials = [];
    public readonly List<(uint Entity, uint Hash, bool Add, byte[]? Data)> Queue = [];
    public readonly List<(uint Entity, uint Hash, bool Add)> Log = [];
    public bool Ignore;  // the engine drops every change
    public int Room = int.MaxValue;  // how many changes its queue takes in a step

    public bool Available => true;
    public bool Exists(uint e) => Entities.ContainsKey(e);
    public bool Has(uint e, uint h) => Entities.TryGetValue(e, out var c) && c.ContainsKey(h);
    public bool IsPlayer(uint e) => Players.Contains(e);
    public WorldPosition? Position(uint e) => Positions.TryGetValue(e, out var p) ? p : null;
    public EntityRef Reference(uint e) => Exists(e) ? new(new EntityId(e), Serials.GetValueOrDefault(e)) : EntityRef.None;

    public (uint Sequence, uint Verb, uint Id)? ReadRuntime(uint e) =>
        Entities.TryGetValue(e, out var c) && c.TryGetValue(Offers.InteractionOfferRuntime, out var b)
            ? (BitConverter.ToUInt32(b, 8), BitConverter.ToUInt32(b, 16), BitConverter.ToUInt32(b, 40))
            : null;

    public int Change(ulong owner, uint e, uint h, byte[]? data, bool add)
    {
        if (Queue.Count >= Room) return 5;  // KILN_ERR_BUFFER_TOO_SMALL
        Queue.Add((e, h, add, data));
        Log.Add((e, h, add));
        return 0;
    }

    public void EndStep()
    {
        if (!Ignore)
            foreach (var (e, h, add, data) in Queue)
                if (Entities.TryGetValue(e, out var c))
                {
                    if (add) c.TryAdd(h, data!);
                    else c.Remove(h);
                }
        Queue.Clear();
    }

    public void Spawn(uint e, params uint[] components) => Entities[e] = components.ToDictionary(h => h, _ => new byte[56]);
}

public sealed class OffersTests : KilnTest
{
    private readonly FakeOfferWorld _w = new();
    private const uint Prop = 500;

    public OffersTests()
    {
        Offers.Reset();
        Offers.World = _w;
        _w.Spawn(Prop);
    }

    public override void Dispose()
    {
        base.Dispose();
        Offers.Reset();
    }

    private void Run(int steps = 1)
    {
        for (var i = 0; i < steps; i++)
        {
            Step();
            _w.EndStep();
        }
    }

    private static readonly uint[] Three =
        [Offers.InteractionOfferRuntime, Offers.ClientInteractionOffer, Offers.CheckPlayerInRange];

    [Fact]
    public void Retired_owner_cannot_queue_a_new_offer_after_cleanup()
    {
        var mod = NewMod("retired");
        mod.Retire();
        As(mod, () =>
        {
            Assert.False(Offers.TryAdd(new EntityId(Prop), null, OfferVerbs.Talk, _ => { }, out var why));
            Assert.Contains("unloading", why);
        });
        Assert.Empty(_w.Queue);
        Assert.Empty(Offers.List());
    }

    [Fact]
    public void Add_puts_the_three_components_on_and_becomes_active()
    {
        var mod = NewMod("a");
        As(mod, () => Offers.Add(new EntityId(Prop), null, OfferVerbs.Talk, _ => { }));
        Assert.Equal(3, _w.Queue.Count);
        Assert.Equal(OfferStatus.Pending, As(mod, () => Offers.Status(new EntityId(Prop))));
        Assert.True(As(mod, () => Offers.IsActive(new EntityId(Prop))));
        _w.EndStep();
        Run();
        Assert.All(Three, h => Assert.True(_w.Has(Prop, h)));
        Assert.Equal(OfferStatus.Active, As(mod, () => Offers.Status(new EntityId(Prop))));
        Assert.Equal((OfferSequences.Touch, OfferVerbs.Talk, 0u), _w.ReadRuntime(Prop));
        Assert.Equal(36, _w.Entities[Prop][Offers.CheckPlayerInRange][0]);  // 32 m and the game's margin
        // another mod sees no offer of its own
        Assert.False(As(NewMod("b"), () => Offers.IsActive(new EntityId(Prop))));
    }

    [Fact]
    public void Refusals_are_the_same_as_kiln_emf()
    {
        var a = NewMod("a");
        var b = NewMod("b");
        _w.Spawn(1);
        _w.Players.Add(1);
        _w.Spawn(2, Offers.InteractionOfferRuntime);  // a chest
        Assert.Contains("never a player", As(a, () => Try(1)));
        Assert.Contains("own offer from the game", As(a, () => Try(2)));
        Assert.Contains("does not exist", As(a, () => Try(999)));
        Assert.Equal("", As(a, () => Try(Prop)));
        Assert.Contains("another mod's offer", As(b, () => Try(Prop)));
        Assert.Throws<InvalidOperationException>(() => As(b, () => Offers.Add(new EntityId(Prop), null, 0, _ => { })));
        // the same offer again: only the handler changes; a different one is refused
        Assert.Equal("", As(a, () => Try(Prop)));
        Assert.Contains("remove it first", As(a, () => Try(Prop, OfferVerbs.Open)));
        Assert.Throws<ArgumentException>(() => As(a, () => Offers.Add(new EntityId(Prop), "", 0, _ => { })));
    }

    private static string Try(uint e, uint verb = OfferVerbs.Use)
    {
        Offers.TryAdd(new EntityId(e), null, verb, _ => { }, out var why);
        return why;
    }

    [Fact]
    public unsafe void Interaction_rechecks_the_specific_guests_distance_and_leaves_native_offers_alone()
    {
        const uint guest = 7;
        const uint native = 8;
        _w.Spawn(guest);
        _w.Spawn(native, Offers.InteractionOfferRuntime);
        _w.Positions[Prop] = new WorldPosition(3, 0, 4);
        _w.Positions[guest] = new WorldPosition(3, 0, 9);
        _w.Serials[Prop] = 11;
        var mod = NewMod("a");
        As(mod, () => Offers.Add(new EntityId(Prop), null, OfferVerbs.Inspect, _ => { }, new OfferOptions { RangeMeters = 5 }));
        _w.EndStep();
        Run();

        var e = new GameplayNative.Event { Kind = GameplayNative.Interact, Actor = guest, Target = Prop };
        Assert.Equal(GameplayNative.Keep, Gameplay.Dispatch(&e));
        _w.Positions[Prop] = new WorldPosition(3, 0, 2);  // 7 m: the range and the 2 m on top
        Assert.Equal(GameplayNative.Keep, Gameplay.Dispatch(&e));
        _w.Positions[Prop] = new WorldPosition(3, 0, 1.9);
        Assert.Equal(GameplayNative.Cancel, Gameplay.Dispatch(&e));
        _w.Positions.Remove(guest);
        Assert.Equal(GameplayNative.Cancel, Gameplay.Dispatch(&e));
        _w.Serials[Prop] = 12;  // reused entity id that still looks like our old offer
        Assert.Equal(GameplayNative.Keep, Gameplay.Dispatch(&e));
        e.Target = native;
        Assert.Equal(GameplayNative.Keep, Gameplay.Dispatch(&e));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public unsafe void Interaction_listener_can_invalidate_the_current_offer(bool replaceTarget)
    {
        const uint guest = 7;
        _w.Spawn(guest);
        _w.Serials[Prop] = 11;
        _w.Positions[Prop] = _w.Positions[guest] = new WorldPosition(3, 0, 4);
        var mod = NewMod("observer");
        As(mod, () => Offers.Add(new EntityId(Prop), null, OfferVerbs.Inspect, _ => { }));
        _w.EndStep();
        Run();
        using var sub = Events.On<InteractEvent>(_ =>
        {
            if (replaceTarget) _w.Serials[Prop]++;
            else _w.Positions[guest] = new WorldPosition(300, 0, 4);
        });
        var e = new GameplayNative.Event { Kind = GameplayNative.Interact, Actor = guest, Target = Prop };
        Assert.Equal(GameplayNative.Cancel, Gameplay.Dispatch(&e));
    }

    // 1.0 review (v1-entityref-alive R1): a prop the save loaded carries kiln.world's incarnation as its EntityRef serial. While
    // kiln.world has no answer (its ledger busy through every try, or it forgot the id), EntityRef.Of gives the prop no serial:
    // that tells nothing, as EntityRef.IsAlive answers then, so the offer stays and its accept runs. Before, a check that met
    // such a moment took the offer off at the next upkeep and dropped the player's accept.
    [Fact]
    public void An_offer_on_a_prop_with_an_incarnation_stays_while_kiln_world_has_no_answer()
    {
        const uint guest = 7;
        _w.Spawn(guest);
        _w.Serials[Prop] = IdentitySources.IncarnationStamp(7, 41);
        var mod = NewMod("a");
        var accepted = 0;
        As(mod, () => Offers.Add(new EntityId(Prop), null, OfferVerbs.Inspect, _ => accepted++));
        _w.EndStep();
        Run();
        Assert.Equal(OfferStatus.Active, As(mod, () => Offers.Status(new EntityId(Prop))));

        _w.Serials[Prop] = 0;  // EntityRef.Of(prop) has no serial now
        Assert.Equal(OfferStatus.Active, As(mod, () => Offers.Status(new EntityId(Prop))));
        Offers.OnAccepted(guest, Prop);
        Assert.Equal(1, accepted);
        Run(Offers.UpkeepSteps + 1);
        Assert.All(Three, h => Assert.True(_w.Has(Prop, h)));
        _w.Serials[Prop] = IdentitySources.IncarnationStamp(7, 41);
        Assert.Equal(OfferStatus.Active, As(mod, () => Offers.Status(new EntityId(Prop))));
    }

    // The other side of the rule: another incarnation is another entity, and a spawn stamp read again without a serial is
    // not kiln.world's "no answer" (as before 1.0): both take the offer off.
    [Theory]
    [InlineData(0x4000_0007_0000_0029UL, 0x4000_0007_0000_002AUL)]  // incarnation 41, then 42 under the id
    [InlineData(0x3000_0000_0000_000BUL, 0UL)]                      // a spawn stamp, then none
    public void An_offer_goes_when_its_prop_is_another_entity(ulong kept, ulong now)
    {
        _w.Serials[Prop] = kept;
        var mod = NewMod("a");
        As(mod, () => Offers.Add(new EntityId(Prop), null, OfferVerbs.Inspect, _ => { }));
        _w.EndStep();
        Run();
        Assert.Equal(OfferStatus.Active, As(mod, () => Offers.Status(new EntityId(Prop))));
        _w.Serials[Prop] = now;
        Assert.Equal(OfferStatus.None, As(mod, () => Offers.Status(new EntityId(Prop))));
    }

    [Fact]
    public void Remove_takes_off_only_what_kiln_added()
    {
        var mod = NewMod("a");
        _w.Spawn(Prop, Offers.CheckPlayerInRange);  // the template already has a range check
        As(mod, () => Offers.Add(new EntityId(Prop), "Ring the bell", 0, _ => { }));
        Assert.Equal(2, _w.Queue.Count);
        _w.EndStep();
        Run();
        Assert.True(As(mod, () => Offers.Remove(new EntityId(Prop))));
        Assert.Equal(OfferStatus.Removing, As(mod, () => Offers.Status(new EntityId(Prop))));
        _w.EndStep();
        Run();
        Assert.False(_w.Has(Prop, Offers.InteractionOfferRuntime));
        Assert.False(_w.Has(Prop, Offers.ClientInteractionOffer));
        Assert.True(_w.Has(Prop, Offers.CheckPlayerInRange));
        Assert.Equal(OfferStatus.None, As(mod, () => Offers.Status(new EntityId(Prop))));
        Assert.False(As(mod, () => Offers.Remove(new EntityId(Prop))));
        Assert.Empty(Offers.List());
    }

    [Fact]
    public void Remove_before_the_components_land_still_cleans_up()
    {
        var mod = NewMod("a");
        As(mod, () => Offers.Add(new EntityId(Prop), null, 0, _ => { }));
        Assert.True(As(mod, () => Offers.Remove(new EntityId(Prop))));
        _w.EndStep();  // the adds land
        Run(3);
        Assert.All(Three, h => Assert.False(_w.Has(Prop, h)));
        Assert.Empty(Offers.List());
    }

    [Fact]
    public void Accept_runs_the_handler_as_its_mod_and_only_while_the_offer_is_kilns()
    {
        var mod = NewMod("a");
        var got = new List<OfferAccepted>();
        ModContext? who = null;
        As(mod, () => Offers.Add(new EntityId(Prop), null, 0, a =>
        {
            got.Add(a);
            who = ModContext.CurrentMod;
        }));
        Offers.OnAccepted(7, Prop);  // still pending: ignored
        Assert.Empty(got);
        _w.EndStep();
        Run();
        Assert.True(Offers.Wanted);
        Offers.OnAccepted(7, Prop);
        Assert.Equal(new OfferAccepted(new EntityId(7), new EntityId(Prop)), Assert.Single(got));
        Assert.Same(mod, who);
        Assert.Equal(1, Offers.List()[0].Accepts);
        // a throwing handler is logged, not propagated
        As(mod, () => Offers.Add(new EntityId(Prop), null, 0, _ => throw new InvalidOperationException("boom")));
        Offers.OnAccepted(7, Prop);
        // the game replaced the runtime: not ours, no handler
        BitConverter.TryWriteBytes(_w.Entities[Prop][Offers.InteractionOfferRuntime].AsSpan(16), OfferVerbs.Open);
        got.Clear();
        As(mod, () => Offers.Add(new EntityId(Prop), null, 0, a => got.Add(a)));
        Offers.OnAccepted(7, Prop);
        Assert.Empty(got);
    }

    [Fact]
    public void Throwing_service_cleanup_does_not_skip_offer_cleanup()
    {
        var mod = NewMod("cleanup-fault");
        mod.Retiring += () => throw new InvalidOperationException("cleanup failed");
        As(mod, () => Offers.Add(new EntityId(Prop), null, 0, _ => { }));
        _w.EndStep();
        Run();
        mod.Retire();
        _w.EndStep();
        Run();
        Assert.All(Three, h => Assert.False(_w.Has(Prop, h)));
        Assert.Empty(Offers.List());
        Assert.False(Offers.Wanted);
    }

    [Fact]
    public void Unload_takes_the_mods_offers_off()
    {
        var mod = NewMod("a");
        _w.Spawn(501);
        As(mod, () =>
        {
            Offers.Add(new EntityId(Prop), null, 0, _ => { });
            Offers.Add(new EntityId(501), null, 0, _ => { });
        });
        _w.EndStep();
        Run();
        mod.Retire();
        _w.EndStep();
        Run();
        foreach (var e in new uint[] { Prop, 501 })
            Assert.All(Three, h => Assert.False(_w.Has(e, h)));
        Assert.Empty(Offers.List());
        Assert.False(Offers.Wanted);
    }

    [Fact]
    public void Gone_entities_and_lost_offers_are_dropped()
    {
        var mod = NewMod("a");
        As(mod, () => Offers.Add(new EntityId(Prop), null, 0, _ => { }));
        _w.EndStep();
        Run();
        _w.Entities.Remove(Prop);
        Run(Offers.UpkeepSteps);
        Assert.Empty(Offers.List());
        Assert.True(Backend.Logged("dropped: the entity is gone"));

        // the engine ignores the adds: the offer is lost and logged
        _w.Spawn(600);
        _w.Ignore = true;
        As(mod, () => Offers.Add(new EntityId(600), null, 0, _ => { }));
        Run(Offers.VerifySteps + 2);
        Assert.True(Backend.Logged("did not land"));
        Assert.False(As(mod, () => Offers.IsActive(new EntityId(600))));
        Assert.Empty(Offers.List());
    }

    // ------------------------------------------------------------------------------------------- Replace ----

    /// <summary>The offer id the game would carry in an accept of what is on the entity now.</summary>
    private uint OfferId(uint e = Prop) => _w.ReadRuntime(e)!.Value.Id;

    private void Active(ModContext mod, Action<OfferAccepted> handler, uint verb = OfferVerbs.Talk)
    {
        As(mod, () => Offers.Add(new EntityId(Prop), null, verb, handler));
        _w.EndStep();
        Run();
    }

    [Fact]
    public void Replace_takes_the_old_offer_off_and_puts_the_new_one_on_without_waiting()
    {
        var mod = NewMod("a");
        var got = new List<string>();
        Active(mod, _ => got.Add("old"));
        var old = OfferId();

        As(mod, () => Offers.Replace(new EntityId(Prop), "Ride", 0, _ => got.Add("new")));
        Assert.Equal(OfferStatus.Pending, As(mod, () => Offers.Status(new EntityId(Prop))));
        Assert.True(As(mod, () => Offers.IsActive(new EntityId(Prop))));
        Assert.Equal(Offers.CustomVerbId("Ride"), Assert.Single(Offers.List()).Verb);  // what it is to be
        // an accept of the old one that was on its way goes to nobody
        Offers.OnAccepted(7, Prop, old);
        Assert.Empty(got);

        for (var i = 0; i < 6 && As(mod, () => Offers.Status(new EntityId(Prop))) == OfferStatus.Pending; i++)
        {
            _w.EndStep();
            Run();
            Offers.OnAccepted(7, Prop, old);
        }
        Assert.Equal(OfferStatus.Active, As(mod, () => Offers.Status(new EntityId(Prop))));
        Assert.All(Three, h => Assert.True(_w.Has(Prop, h)));
        Assert.Equal(Offers.CustomVerbId("Ride"), _w.ReadRuntime(Prop)!.Value.Verb);
        Assert.Empty(got);
        // the new one counts on, so the game declines an old press, and an old accept that arrives late is nobody's
        Assert.True(OfferId() > old);
        Offers.OnAccepted(7, Prop, old);
        Assert.Empty(got);
        Offers.OnAccepted(7, Prop, OfferId());
        Assert.Equal(["new"], got);
        Assert.Equal(1, Assert.Single(Offers.List()).Accepts);
    }

    [Fact]
    public void Replace_after_an_accept_counts_on_from_the_games_own_count()
    {
        var mod = NewMod("a");
        Active(mod, _ => { });
        BitConverter.TryWriteBytes(_w.Entities[Prop][Offers.InteractionOfferRuntime].AsSpan(40), 41u);  // accepted 41 times
        As(mod, () => Offers.Replace(new EntityId(Prop), null, OfferVerbs.Open, _ => { }));
        for (var i = 0; i < 4; i++) { _w.EndStep(); Run(); }
        Assert.Equal(42u, OfferId());
        // and on again
        As(mod, () => Offers.Replace(new EntityId(Prop), null, OfferVerbs.Read, _ => { }));
        for (var i = 0; i < 4; i++) { _w.EndStep(); Run(); }
        Assert.Equal(43u, OfferId());
    }

    [Fact]
    public void Replace_with_the_same_words_changes_only_the_handler()
    {
        var mod = NewMod("a");
        var got = new List<string>();
        Active(mod, _ => got.Add("old"));
        _w.Log.Clear();
        As(mod, () => Offers.Replace(new EntityId(Prop), null, OfferVerbs.Talk, _ => got.Add("new")));
        Assert.Empty(_w.Queue);
        Assert.Equal(OfferStatus.Active, As(mod, () => Offers.Status(new EntityId(Prop))));
        Offers.OnAccepted(7, Prop, OfferId());
        Assert.Equal(["new"], got);
        Assert.Empty(_w.Log);
        // other options are another offer: they would be lost otherwise
        As(mod, () => Offers.Replace(new EntityId(Prop), null, OfferVerbs.Talk, _ => got.Add("near"),
            new OfferOptions { RangeMeters = 5 }));
        Assert.Equal(OfferStatus.Pending, As(mod, () => Offers.Status(new EntityId(Prop))));
        for (var i = 0; i < 4; i++) { _w.EndStep(); Run(); }
        Assert.Equal(9, _w.Entities[Prop][Offers.CheckPlayerInRange][0]);  // 5 m and the game's margin
    }

    [Fact]
    public void Replace_takes_the_last_call_also_after_Remove_and_before_the_first_one_landed()
    {
        var mod = NewMod("a");
        var got = new List<string>();
        // before the components of the first landed
        As(mod, () => Offers.Add(new EntityId(Prop), null, OfferVerbs.Talk, _ => got.Add("one")));
        As(mod, () => Offers.Replace(new EntityId(Prop), null, OfferVerbs.Open, _ => got.Add("two")));
        As(mod, () => Offers.Replace(new EntityId(Prop), null, OfferVerbs.Read, _ => got.Add("three")));
        Assert.Equal(OfferStatus.Pending, As(mod, () => Offers.Status(new EntityId(Prop))));
        for (var i = 0; i < 6; i++) { _w.EndStep(); Run(); }
        Assert.Equal(OfferStatus.Active, As(mod, () => Offers.Status(new EntityId(Prop))));
        Assert.Equal(OfferVerbs.Read, _w.ReadRuntime(Prop)!.Value.Verb);
        Offers.OnAccepted(7, Prop, OfferId());
        Assert.Equal(["three"], got);

        // right after Remove, where TryAdd still refuses
        Assert.True(As(mod, () => Offers.Remove(new EntityId(Prop))));
        Assert.Contains("still being taken off", As(mod, () => Try(Prop, OfferVerbs.Open)));
        As(mod, () => Offers.Replace(new EntityId(Prop), null, OfferVerbs.Sit, _ => got.Add("four")));
        // the same again is the same offer: only the handler
        Assert.Equal("", As(mod, () => Try(Prop, OfferVerbs.Sit)));
        Assert.Contains("remove it first", As(mod, () => Try(Prop, OfferVerbs.Read)));
        for (var i = 0; i < 6; i++) { _w.EndStep(); Run(); }
        Assert.Equal(OfferVerbs.Sit, _w.ReadRuntime(Prop)!.Value.Verb);
    }

    [Fact]
    public void Remove_and_unload_drop_a_waiting_replacement()
    {
        var mod = NewMod("a");
        Active(mod, _ => { });
        As(mod, () => Offers.Replace(new EntityId(Prop), null, OfferVerbs.Open, _ => { }));
        Assert.True(As(mod, () => Offers.Remove(new EntityId(Prop))));
        Assert.Equal(OfferStatus.Removing, As(mod, () => Offers.Status(new EntityId(Prop))));
        for (var i = 0; i < 6; i++) { _w.EndStep(); Run(); }
        Assert.All(Three, h => Assert.False(_w.Has(Prop, h)));
        Assert.Empty(Offers.List());

        Active(mod, _ => { });
        As(mod, () => Offers.Replace(new EntityId(Prop), null, OfferVerbs.Open, _ => { }));
        mod.Retire();
        for (var i = 0; i < 6; i++) { _w.EndStep(); Run(); }
        Assert.All(Three, h => Assert.False(_w.Has(Prop, h)));
        Assert.Empty(Offers.List());
        Assert.False(Offers.Wanted);
    }

    [Fact]
    public void Replace_adds_where_nothing_is_and_refuses_what_Add_refuses()
    {
        var a = NewMod("a");
        var b = NewMod("b");
        _w.Spawn(2, Offers.InteractionOfferRuntime);  // a chest
        Assert.Equal("", As(a, () => TryReplace(Prop)));
        Assert.Equal(3, _w.Queue.Count);
        Assert.Contains("another mod's offer", As(b, () => TryReplace(Prop, OfferVerbs.Open)));
        Assert.Throws<InvalidOperationException>(() => As(b, () => Offers.Replace(new EntityId(Prop), null, 0, _ => { })));
        Assert.Contains("own offer from the game", As(a, () => TryReplace(2)));
        Assert.Contains("does not exist", As(a, () => TryReplace(999)));
        Assert.Throws<ArgumentException>(() => As(a, () => Offers.Replace(new EntityId(Prop), "", 0, _ => { })));
        // a refused replacement leaves the old one as it was
        _w.EndStep();
        Run();
        Assert.Equal(OfferStatus.Active, As(a, () => Offers.Status(new EntityId(Prop))));
        Assert.Equal(OfferVerbs.Use, _w.ReadRuntime(Prop)!.Value.Verb);
    }

    [Fact]
    public void A_replacement_the_game_leaves_no_room_for_is_logged()
    {
        var mod = NewMod("a");
        Active(mod, _ => { });
        As(mod, () => Offers.Replace(new EntityId(Prop), null, OfferVerbs.Open, _ => { }));
        _w.EndStep();
        _w.Entities[Prop][Offers.InteractionOfferRuntime] = new byte[56];  // the game put its own offer there
        for (var i = 0; i < Offers.VerifySteps + 2; i++) { Run(); _w.EndStep(); }  // the removal is given up
        Assert.True(Backend.Logged("could not be put on"));
        Assert.Equal(OfferStatus.None, As(mod, () => Offers.Status(new EntityId(Prop))));
        Assert.Empty(Offers.List());
    }

    [Theory]
    [InlineData(0)]  // nothing of the new offer fits
    [InlineData(1)]  // its first component does, and comes off again
    [InlineData(2)]
    public void A_replacement_waits_for_room_in_the_change_queue(int room)
    {
        var mod = NewMod("a");
        var got = new List<string>();
        Active(mod, _ => got.Add("old"));
        var old = OfferId();
        As(mod, () => Offers.Replace(new EntityId(Prop), null, OfferVerbs.Open, _ => got.Add("new")));
        _w.EndStep();
        _w.Room = room;  // other mods' changes fill it just when the old one is off
        for (var i = 0; i < 20; i++) { Run(); }
        Assert.Equal(OfferStatus.Pending, As(mod, () => Offers.Status(new EntityId(Prop))));
        Assert.Equal(OfferVerbs.Open, Assert.Single(Offers.List()).Verb);
        _w.Room = int.MaxValue;
        for (var i = 0; i < 6; i++) Run();
        Assert.Equal(OfferStatus.Active, As(mod, () => Offers.Status(new EntityId(Prop))));
        Assert.Equal(OfferVerbs.Open, _w.ReadRuntime(Prop)!.Value.Verb);
        Assert.False(Backend.Logged("could not be put on"));
        Assert.True(OfferId() > old);
        Offers.OnAccepted(7, Prop, OfferId());
        Assert.Equal(["new"], got);
    }

    [Fact]
    public void Remove_drops_a_replacement_that_waits_for_room()
    {
        var mod = NewMod("a");
        Active(mod, _ => { });
        As(mod, () => Offers.Replace(new EntityId(Prop), null, OfferVerbs.Open, _ => { }));
        _w.EndStep();
        _w.Room = 0;
        Run(3);
        Assert.True(As(mod, () => Offers.Remove(new EntityId(Prop))));
        _w.Room = int.MaxValue;
        Run(3);
        Assert.All(Three, h => Assert.False(_w.Has(Prop, h)));
        Assert.Equal(OfferStatus.None, As(mod, () => Offers.Status(new EntityId(Prop))));
        Assert.False(Offers.Wanted);
    }

    [Fact]
    public void Replace_says_why_when_the_game_took_the_entity_over_meanwhile()
    {
        var mod = NewMod("a");
        Active(mod, _ => { });
        _w.Spawn(Prop, Offers.InteractionOfferRuntime);  // the game's own offer now, and nothing of the mod's left
        Assert.Contains("own offer from the game", As(mod, () => TryReplace(Prop, OfferVerbs.Open)));
        Assert.Equal(OfferStatus.None, As(mod, () => Offers.Status(new EntityId(Prop))));
        Assert.Empty(_w.Queue);
    }

    private static string TryReplace(uint e, uint verb = OfferVerbs.Use)
    {
        Offers.TryReplace(new EntityId(e), null, verb, _ => { }, out var why);
        return why;
    }

    [Fact]
    public void Runtime_bytes_and_custom_verbs_match_emf()
    {
        var s = Offers.SpecOf("Ring", 0, new OfferOptions { LowPriority = true, BuildMode = true, RangeMeters = 5 });
        var b = Offers.RuntimeBytes(s);
        Assert.Equal(56, b.Length);
        Assert.Equal(OfferSequences.Touch, BitConverter.ToUInt32(b, 8));
        Assert.Equal(Offers.CustomVerbId("Ring"), BitConverter.ToUInt32(b, 16));
        Assert.Equal(1, b[47]);
        Assert.Equal(1, b[48]);
        Assert.Equal(5, s.Range);
        Assert.Equal(OfferVerbs.Use, Offers.SpecOf(null, 0, null).Verb);
        // FNV-1a-32 of "emf.verb:" (empty suffix) computed independently
        var h = 2166136261u;
        foreach (var c in "emf.verb:Ring"u8) h = (h ^ c) * 16777619u;
        Assert.Equal(h, Offers.CustomVerbId("Ring"));
    }

    [Fact]
    public void Yielding_kiln_offer_gives_way_to_a_mods_offer_and_fires_onYielded()
    {
        var yielded = new List<EntityId>();
        var mod = NewMod("ride");
        Assert.True(Offers.TryAddYielding(new EntityId(Prop), OfferVerbs.Talk, _ => { },
            e => yielded.Add(e), null, out var why, new OfferOptions { RangeMeters = 5 }));
        Assert.Equal("", why);
        _w.EndStep();
        Run();
        Assert.Equal(OfferStatus.Active, Offers.StatusAs(null, new EntityId(Prop)));
        Assert.Equal((OfferSequences.Touch, OfferVerbs.Talk, 0u), _w.ReadRuntime(Prop));
        var talk = OfferId();

        // Another mod puts its riding offer on the same creature -> Kiln's Talk offer yields without throwing.
        var accepted = 0;
        As(mod, () => Offers.Add(new EntityId(Prop), null, OfferVerbs.Sit, _ => accepted++));
        Assert.Single(yielded, new EntityId(Prop));
        Assert.Equal(OfferStatus.Pending, As(mod, () => Offers.Status(new EntityId(Prop))));

        // Step 1: Kiln's Talk components are removed and the mod's Sit components are queued.
        _w.EndStep();
        Run();
        // Step 2: Mod's Sit components land and become Active.
        Run();
        Assert.Equal(OfferStatus.Active, As(mod, () => Offers.Status(new EntityId(Prop))));
        Assert.Equal(OfferStatus.None, Offers.StatusAs(null, new EntityId(Prop)));
        Assert.Equal((OfferSequences.Touch, OfferVerbs.Sit, talk + 1), _w.ReadRuntime(Prop));

        // An accept of Kiln's own offer that was still on its way is nobody's; a new one runs the mod's handler.
        Offers.OnAccepted(7, Prop, talk);
        Assert.Equal(0, accepted);
        Offers.OnAccepted(7, Prop, OfferId());
        Assert.Equal(1, accepted);
    }

    [Fact]
    public void A_mods_offer_in_place_of_Kilns_own_waits_for_room_and_can_be_replaced_meanwhile()
    {
        var got = new List<string>();
        var mod = NewMod("ride");
        Assert.True(Offers.TryAddYielding(new EntityId(Prop), OfferVerbs.Talk, _ => got.Add("talk"), null, null, out _, null));
        _w.EndStep();
        Run();

        As(mod, () => Offers.Add(new EntityId(Prop), null, OfferVerbs.Sit, _ => got.Add("sit")));
        Assert.True(Offers.HasOtherOffer(Prop, null));
        var listed = Assert.Single(Offers.List());  // what it is to be
        Assert.Equal(("ride", OfferVerbs.Sit), (listed.Owner, listed.Verb));
        _w.EndStep();
        _w.Room = 0;  // other mods' changes fill the queue just when Kiln's own is off
        Run(3);
        Assert.Equal(OfferStatus.Pending, As(mod, () => Offers.Status(new EntityId(Prop))));
        As(mod, () => Offers.Replace(new EntityId(Prop), null, OfferVerbs.Open, _ => got.Add("open")));
        _w.Room = int.MaxValue;
        for (var i = 0; i < 6; i++) { Run(); _w.EndStep(); }
        Assert.Equal(OfferStatus.Active, As(mod, () => Offers.Status(new EntityId(Prop))));
        Assert.Equal(OfferVerbs.Open, _w.ReadRuntime(Prop)!.Value.Verb);
        Assert.False(Backend.Logged("could not be put on"));
        Offers.OnAccepted(7, Prop, OfferId());
        Assert.Equal(["open"], got);
    }

    [Fact]
    public unsafe void CanAccept_gate_cancels_disallowed_player_interaction()
    {
        const uint peer10 = 10;
        const uint peer33 = 30;
        _w.Spawn(peer10);
        _w.Spawn(peer33);
        _w.Positions[Prop] = _w.Positions[peer10] = _w.Positions[peer33] = new WorldPosition(0, 0, 0);
        Assert.True(Offers.TryAddYielding(new EntityId(Prop), OfferVerbs.Talk, _ => { },
            null, p => p.Value == peer10, out _, new OfferOptions { RangeMeters = 5 }));
        _w.EndStep();
        Run();

        var e33 = new GameplayNative.Event { Kind = GameplayNative.Interact, Actor = peer33, Target = Prop };
        Assert.Equal(GameplayNative.Cancel, Gameplay.Dispatch(&e33));
        var e10 = new GameplayNative.Event { Kind = GameplayNative.Interact, Actor = peer10, Target = Prop };
        Assert.Equal(GameplayNative.Keep, Gameplay.Dispatch(&e10));
    }
}

// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>Loot reach and instant pickup (PlayerRules.LootReach and InstantPickup, since 1.0): how rule sets combine,
/// validation and denial, and Kiln's collector over a made-up game: it accepts, waits, asks the game for the loot once,
/// and never twice for the same contents. What the game's loot pass does with a reach is native
/// (native/services/items/tests/loot_runtime_test.cpp).</summary>
public sealed class LootRulesTests : IDisposable
{
    private static readonly EntityId P = new(7), Q = new(8), Corpse = new(100);

    private static EffectiveRules Combine(params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), RulesLimits.Default);

    private sealed class Tick(Action stopped) : IDisposable
    {
        public void Dispose() => stopped();
    }

    // One game: containers with units in them, what each player carries, and the offer each container makes.
    private sealed class Game : ILootCollectWorld
    {
        public readonly Dictionary<EntityId, uint> Holds = new() { [Corpse] = 7 };
        public readonly Dictionary<EntityId, uint> Bags = [];
        public readonly Dictionary<EntityId, (uint Id, uint By)> Accepted = [];
        public readonly List<(EntityId Player, EntityId Entity)> Accepts = [], Loots = [];
        public readonly List<EntityId> Noted = [];  // taking these counts for a quest
        public readonly HashSet<EntityId> Busiers = [], Locked = [];
        public uint Room = 100;  // units one request can move
        public bool AnswersAccept = true;
        public Action<ulong>? Step;
        public long Millis { get; set; } = 1000;

        public uint Everything => (uint)(Holds.Values.Sum(v => v) + Bags.Values.Sum(v => v));
        public string? Unavailable() => null;
        public void NewPass() { }
        public bool MayCollect(EntityId player) => true;
        public bool Busy(EntityId player) => Busiers.Contains(player);
        public IReadOnlyList<EntityId> Near(EntityId player, LootSources source, double radius) =>
            source == LootSources.Corpses ? [.. Holds.Keys] : [];
        public bool Takeable(EntityId entity, LootSources source) => !Locked.Contains(entity) && Holds.GetValueOrDefault(entity) > 0;
        public LootOffer? Offer(EntityId entity)
        {
            var a = Accepted.GetValueOrDefault(entity);
            return new LootOffer(true, 3, 0, a.Id, a.By);
        }
        public ulong Contents(EntityId entity) => Holds.GetValueOrDefault(entity);
        public Task<IReadOnlyList<LootKnowledge>?> Knowledge(EntityId entity, EntityId player) =>
            Task.FromResult<IReadOnlyList<LootKnowledge>?>(Noted.Contains(entity) ? [new LootKnowledge(1, 1, 1)] : []);
        public void Accept(EntityId player, EntityId entity, uint offerId)
        {
            Accepts.Add((player, entity));
            if (AnswersAccept) Accepted[entity] = (offerId, player.Value);
        }
        public void Loot(EntityId player, EntityId entity, uint offerId)
        {
            Loots.Add((player, entity));
            var moved = Math.Min(Room, Holds[entity]);  // the game moves what fits and leaves the rest
            Holds[entity] -= moved;
            Bags[player] = Bags.GetValueOrDefault(player) + moved;
        }
        public void Mark(EntityId entity, EntityId player, LootSources source) { }
        public IDisposable? AddTick(Action<ulong> step)
        {
            Step = step;
            return new Tick(() => Step = null);
        }
    }

    private readonly Game _game = new();
    private readonly ILootCollectWorld _was = LootCollector.World;
    private ulong _step;

    public LootRulesTests()
    {
        LootCollector.Forget();
        LootCollector.World = _game;
    }

    public void Dispose()
    {
        LootCollector.Forget();
        LootCollector.World = _was;
    }

    // `passes` passes of the collector, a quarter of a second apart.
    private void Run(int passes)
    {
        for (var i = 0; i < passes; i++)
        {
            _game.Step?.Invoke(_step);
            _step += LootCollector.PassSteps;
            _game.Millis += 250;
        }
    }

    private static readonly LootReachRule Corpses = new(Corpses: 20);

    [Fact]
    public void Several_rule_sets_give_the_largest_reach_of_each_and_a_false_wins_for_instant_pickup()
    {
        var r = Combine(new PlayerRules { LootReach = new(Loose: 10, Corpses: 30), InstantPickup = true },
            new PlayerRules { LootReach = new(Loose: 25, Plants: 8) });
        Assert.Equal(new LootReachRule(25, 30, null, 8), r.LootReach);
        Assert.True(r.InstantPickup);
        Assert.False(r.IsDefault);
        Assert.False(Combine(new PlayerRules { InstantPickup = true }, new PlayerRules { InstantPickup = false }).InstantPickup);
        var nothing = Combine(new PlayerRules { LootReach = new() });
        Assert.Null(nothing.LootReach);
        Assert.True(Combine().IsDefault);
        Assert.Null(PlayerRules.Creative.LootReach);
    }

    [Fact]
    public void A_reach_is_a_distance_up_to_200_metres()
    {
        foreach (var bad in new[] { 0, -1, 200.5, double.NaN, double.PositiveInfinity })
            Assert.Contains(new PlayerRules { LootReach = new(Chests: bad) }.Problems(), p => p.StartsWith("lootReach.chests: "));
        Assert.Empty(new PlayerRules { LootReach = new(1, 2, 3, LootReachRule.MaxMetres) }.Problems());
    }

    [Fact]
    public void What_a_build_cannot_do_is_denied_and_the_rest_stands()
    {
        var on = Combine(new PlayerRules { LootReach = new(Loose: 10, Corpses: 30), InstantPickup = true });
        Assert.Same(on, RulesCrafting.Supported(on, uint.MaxValue));
        var noReach = RulesCrafting.Supported(on, uint.MaxValue, lootReach: false);
        Assert.Equal(new LootReachRule(Corpses: 30), noReach.LootReach);
        Assert.Contains("lootReachUnavailable", noReach.Denied);
        var noCollect = RulesCrafting.Supported(on, uint.MaxValue, lootCollect: false);
        Assert.Equal(new LootReachRule(Loose: 10), noCollect.LootReach);
        Assert.Contains("lootCollectUnavailable", noCollect.Denied);
        var none = RulesCrafting.Supported(on, uint.MaxValue, lootReach: false, lootInstant: false, lootCollect: false);
        Assert.Null(none.LootReach);
        Assert.False(none.InstantPickup);
        Assert.Contains("instantPickupUnavailable", none.Denied);
    }

    [Fact]
    public void Nobody_who_collects_nothing_costs_a_tick()
    {
        LootCollector.Set(P, null);
        LootCollector.Set(P, new LootReachRule(Loose: 50));  // the game's own pass does that one
        Assert.False(LootCollector.Ticking);
        Assert.Null(_game.Step);
        LootCollector.Set(P, Corpses);
        Assert.True(LootCollector.Ticking);
        LootCollector.Set(P, null);
        Assert.False(LootCollector.Ticking);
        Assert.Empty(LootCollector.Attempts);
    }

    [Fact]
    public void A_corpse_is_accepted_left_half_a_second_and_asked_for_once()
    {
        LootCollector.Set(P, Corpses);
        Run(3);  // seen, its knowledge read, accepted
        Assert.Single(_game.Accepts);
        Run(1);  // the game let the player in
        Assert.Empty(_game.Loots);
        Run(1);  // 250 ms: not yet
        Assert.Empty(_game.Loots);
        Run(1);
        Assert.Single(_game.Loots);
        Run(40);
        Assert.Single(_game.Loots);
        Assert.Single(_game.Accepts);
        Assert.Equal((0u, 7u, 7u), (_game.Holds[Corpse], _game.Bags[P], _game.Everything));
    }

    [Fact]
    public void Two_players_at_one_corpse_take_turns_and_nothing_is_doubled()
    {
        _game.Room = 4;
        LootCollector.Set(P, Corpses);
        LootCollector.Set(Q, Corpses);
        for (var i = 0; i < 80; i++)
        {
            Run(1);
            Assert.Equal(7u, _game.Everything);
            // the other player accepts only once the first one's request is answered
            Assert.True(LootCollector.Attempts.Count(a => a.Value.Phase is LootCollector.Phase.Accepting or LootCollector.Phase.Settling or LootCollector.Phase.Sent) <= 1);
        }
        Assert.Equal(0u, _game.Holds[Corpse]);
        Assert.Equal(7u, _game.Bags.Values.Aggregate(0u, (a, b) => a + b));
        Assert.Equal(2, _game.Loots.Count);
    }

    [Fact]
    public void Full_bags_wait_for_the_corpse_to_change()
    {
        _game.Room = 0;
        LootCollector.Set(P, Corpses);
        Run(60);
        Assert.Single(_game.Loots);
        Assert.Equal((7u, 7u), (_game.Holds[Corpse], _game.Everything));
        _game.Room = 100;
        Run(8);
        Assert.Single(_game.Loots);  // nothing changed: nothing asked
        _game.Holds[Corpse] = 8;     // something was put in
        Run(20);
        Assert.Equal((2, 0u, 8u), (_game.Loots.Count, _game.Holds[Corpse], _game.Bags[P]));
    }

    [Fact]
    public void What_a_quest_counts_and_what_is_locked_are_left()
    {
        _game.Holds[new EntityId(101)] = 1;
        _game.Noted.Add(Corpse);
        _game.Locked.Add(new EntityId(101));
        LootCollector.Set(P, Corpses);
        Run(40);
        Assert.Empty(_game.Accepts);
        Assert.Equal(8u, _game.Everything);
    }

    [Fact]
    public void A_player_in_an_action_is_not_interrupted()
    {
        _game.Busiers.Add(P);
        LootCollector.Set(P, Corpses);
        Run(20);
        Assert.Empty(_game.Accepts);
        _game.Busiers.Clear();
        Run(8);
        Assert.Single(_game.Loots);
    }

    [Fact]
    public void A_player_who_leaves_or_a_world_that_closes_in_the_middle_asks_for_nothing_more()
    {
        LootCollector.Set(P, Corpses);
        Run(4);  // accepted, filling
        LootCollector.Set(P, null);
        Run(10);
        Assert.Empty(_game.Loots);
        Assert.Equal((7u, 7u), (_game.Holds[Corpse], _game.Everything));

        LootCollector.Set(Q, Corpses);
        Run(4);
        LootCollector.Forget();
        Assert.False(LootCollector.Ticking);
        Assert.Empty(LootCollector.Attempts);
        Assert.Empty(_game.Loots);
    }

    [Fact]
    public void An_accept_the_game_does_not_take_is_tried_a_few_times_and_then_left()
    {
        _game.AnswersAccept = false;
        LootCollector.Set(P, Corpses);
        Run(100);
        Assert.Equal(LootCollector.MaxTries, _game.Accepts.Count);
        Assert.Empty(_game.Loots);
    }
}

// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Api.Tests;

/// <summary>
/// Offers in a world whose range check behaves as the game's (docs/re/gameplay.md, "Who sets PlayerInRange"): every step,
/// for every entity with CheckPlayerInRange, on positions cut to whole metres. PlayerInRange comes on within
/// <c>distanceInMeter - 2</c> of a player and goes off beyond <c>distanceInMeter + 2</c> of all of them; what a step
/// finds is on the entity in the next one. With more than three players in, a server world leaves out the limits themselves:
/// on nearer than <c>distanceInMeter - 2</c>, off from <c>distanceInMeter + 2</c>.
/// </summary>
public sealed class OfferRangeTests : KilnTest
{
    private const uint Creature = 500, PlayerInRange = 0x721A46F6u;
    private readonly FakeOfferWorld _w = new();
    private readonly List<(uint Entity, bool In)> _found = [];

    public OfferRangeTests()
    {
        Offers.Reset();
        Offers.World = _w;
        _w.Spawn(Creature);
    }

    public override void Dispose()
    {
        base.Dispose();
        Offers.Reset();
    }

    private void Player(uint id, WorldPosition at)
    {
        _w.Spawn(id);
        _w.Players.Add(id);
        _w.Positions[id] = at;
    }

    private bool Lit => _w.Has(Creature, PlayerInRange);

    private static long Squared(WorldPosition a, WorldPosition b)
    {
        static long Metres(double v) => (long)Math.Floor(v);
        long x = Metres(a.X) - Metres(b.X), y = Metres(a.Y) - Metres(b.Y), z = Metres(a.Z) - Metres(b.Z);
        return x * x + y * y + z * z;
    }

    // One step of the server: Kiln's upkeep, the queued component changes, then the game's range check.
    private void Run(int steps)
    {
        for (var i = 0; i < steps; i++)
        {
            Step();
            _w.EndStep();
            foreach (var (e, near) in _found)
                if (_w.Entities.TryGetValue(e, out var set))
                {
                    if (near) set[PlayerInRange] = [0];
                    else set.Remove(PlayerInRange);
                }
            _found.Clear();
            foreach (var (e, set) in _w.Entities)
            {
                if (!set.TryGetValue(Offers.CheckPlayerInRange, out var range) || !_w.Positions.TryGetValue(e, out var at)) continue;
                long metres = range[0], on = metres <= 1 ? 0 : metres - 2, off = metres + 2;
                var isIn = set.ContainsKey(PlayerInRange);
                var limit = isIn ? off * off : on * on;
                var strict = _w.Players.Count > 3;
                var near = _w.Players.Any(p => Squared(_w.Positions[p], at) is var d && (strict ? d < limit : d <= limit));
                if (near != isIn) _found.Add((e, near));
            }
        }
    }

    private void Add(ModContext mod, byte range) => As(mod, () =>
        Offers.Add(new EntityId(Creature), null, OfferVerbs.Pet, _ => { }, new OfferOptions { RangeMeters = range }));

    [Theory]
    [InlineData(2.4)]
    [InlineData(3.0)]
    [InlineData(3.5)]
    [InlineData(4.0)]
    public void The_prompt_comes_on_while_player_and_creature_stand_still(double distance)
    {
        _w.Positions[Creature] = new WorldPosition(3760.2, 80.5, 1420.0);
        Player(1, new WorldPosition(3760.2, 80.5, 1420.0 + distance));
        Add(NewMod("a"), 4);
        Run(3);
        Assert.True(Lit);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(4, 0)]
    [InlineData(6, 0)]
    [InlineData(32, 0)]
    [InlineData(1, 3)]
    [InlineData(2, 3)]
    [InlineData(4, 3)]
    [InlineData(32, 3)]
    public void Every_player_within_the_range_counts_wherever_the_whole_metres_fall(byte range, int farAway)
    {
        var mod = NewMod("a");
        for (uint p = 2; p < 2 + farAway; p++) Player(p, new WorldPosition(5000, 10, 5000));
        var random = new Random(range);
        for (var i = 0; i < 200; i++)
        {
            _w.Spawn(Creature);
            Offers.Reset();
            Offers.World = _w;
            double Any() => random.NextDouble() * 2 - 1;
            var (x, y, z) = (Any(), Any(), Any());
            var scale = range * 0.999 / Math.Sqrt(x * x + y * y + z * z);
            var at = new WorldPosition(-40 + Any(), 10 + Any(), 70 + Any());
            _w.Positions[Creature] = at;
            Player(1, new WorldPosition(at.X + x * scale, at.Y + y * scale, at.Z + z * scale));
            Add(mod, range);
            Run(3);
            Assert.True(Lit, $"{at} and {_w.Positions[1]}");
        }
    }

    [Fact]
    public void Nobody_near_keeps_it_dark_until_somebody_comes_and_the_game_ends_it_when_all_have_left()
    {
        _w.Positions[Creature] = new WorldPosition(100, 10, 100);
        Player(1, new WorldPosition(130, 10, 100));
        Player(2, new WorldPosition(100, 10, 130));
        var mod = NewMod("a");
        Add(mod, 4);
        Run(5);
        Assert.False(Lit);
        Assert.Equal(OfferStatus.Active, As(mod, () => Offers.Status(new EntityId(Creature))));

        _w.Positions[1] = _w.Positions[2] = new WorldPosition(103.5, 10, 100);
        Run(2);
        Assert.True(Lit);
        _w.Positions[1] = new WorldPosition(130, 10, 100);
        Run(5);
        Assert.True(Lit);  // the other player is still there
        _w.Positions[Creature] = new WorldPosition(115, 10, 100);  // the creature walks off
        Run(2);
        Assert.False(Lit);
    }

    [Fact]
    public void A_player_who_leaves_in_the_same_step_does_not_keep_it_on()
    {
        _w.Positions[Creature] = new WorldPosition(100, 10, 100);
        Player(1, new WorldPosition(103, 10, 100));
        Add(NewMod("a"), 4);
        _w.Positions[1] = new WorldPosition(150, 10, 100);
        Run(5);
        Assert.False(Lit);
    }

    [Fact]
    public void Taken_off_and_put_on_again_it_follows_the_players_again()
    {
        var mod = NewMod("a");
        _w.Positions[Creature] = new WorldPosition(100, 10, 100);
        Player(1, new WorldPosition(103.5, 10, 100));
        Add(mod, 4);
        Run(3);
        Assert.True(As(mod, () => Offers.Remove(new EntityId(Creature))));
        Run(3);
        Assert.False(_w.Has(Creature, Offers.CheckPlayerInRange));
        Assert.True(Lit);  // without the check the game leaves its mark where it is
        _w.Positions[1] = new WorldPosition(130, 10, 100);
        Add(mod, 4);
        Run(3);
        Assert.False(Lit);
        _w.Positions[1] = new WorldPosition(103.5, 10, 100);
        Run(2);
        Assert.True(Lit);
    }

    [Fact]
    public void A_range_check_the_entity_already_had_keeps_its_own_distance()
    {
        var mod = NewMod("a");
        _w.Entities[Creature][Offers.CheckPlayerInRange] = [9];
        Add(mod, 4);
        Run(3);
        Assert.Equal([9], _w.Entities[Creature][Offers.CheckPlayerInRange]);
        As(mod, () => Offers.Remove(new EntityId(Creature)));
        Run(3);
        Assert.Equal([9], _w.Entities[Creature][Offers.CheckPlayerInRange]);
    }

    // How far a press counts. The server's own game hands on a press only from a player within 1.25 m of the entity's body
    // (docs/re/gameplay.md), so what is asked here is the mod's range, measured to the entity's position, and 2 m.
    private bool Refused(uint player) => Offers.RejectRequest(player, Offers.CurrentOffer(Creature));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(32)]
    public void A_press_at_the_end_of_a_body_as_long_as_the_range_is_taken(byte range)
    {
        var random = new Random(range);
        var mod = NewMod("a");
        for (var i = 0; i < 200; i++)
        {
            double Any() => random.NextDouble() * 2 - 1;
            var (x, y, z) = (Any(), Any(), Any());
            var length = Math.Sqrt(x * x + y * y + z * z);
            var at = new WorldPosition(-40 + Any(), 10 + Any(), 70 + Any());
            WorldPosition Away(double d) => new(at.X + x / length * d, at.Y + y / length * d, at.Z + z / length * d);
            _w.Spawn(Creature);
            Offers.Reset();
            Offers.World = _w;
            _w.Positions[Creature] = at;
            Player(1, at);
            Add(mod, range);
            Run(3);
            _w.Positions[1] = Away(range + 1.25);  // as far from that end as the game lets a player press
            Assert.False(Refused(1), $"{at} and {_w.Positions[1]}");
            _w.Positions[1] = Away(range + 1.99);  // and it ran on for a step
            Assert.False(Refused(1), $"{at} and {_w.Positions[1]}");
            _w.Positions[1] = Away(range + 2.01);
            Assert.True(Refused(1), $"{at} and {_w.Positions[1]}");
        }
    }

    [Theory]
    [InlineData(2, 4.0, false)]
    [InlineData(2, 4.1, true)]
    [InlineData(2, 8.0, true)]
    [InlineData(4, 8.0, true)]
    [InlineData(255, 257.0, false)]
    [InlineData(255, 257.1, true)]
    public void The_range_stays_a_limit(byte range, double distance, bool refused)
    {
        _w.Positions[Creature] = new WorldPosition(100, 10, 100);
        Player(1, new WorldPosition(100, 10, 100));
        Add(NewMod("shop"), range);
        Run(3);
        _w.Positions[1] = new WorldPosition(100, 10, 100 + distance);
        Assert.Equal(refused, Refused(1));
    }

    private string[] Said(string part)
    {
        lock (Backend.Lines) return Backend.Lines.Where(l => l.Contains(part, StringComparison.Ordinal)).ToArray();
    }

    [Fact]
    public void A_press_turned_down_for_its_distance_is_said_once_for_a_prompt()
    {
        const uint other = 501;
        _w.Spawn(other);
        _w.Positions[Creature] = _w.Positions[other] = new WorldPosition(100, 10, 100);
        Player(1, new WorldPosition(100, 10, 100));
        var mod = NewMod("fox");
        Add(mod, 4);
        As(mod, () => Offers.Add(new EntityId(other), null, OfferVerbs.Pet, _ => { }, new OfferOptions { RangeMeters = 4 }));
        Run(3);
        Assert.False(Refused(1));
        Assert.Empty(Said("turned down"));
        _w.Positions[1] = new WorldPosition(106.02, 10, 100);
        Assert.True(Refused(1));
        Assert.True(Refused(1));
        Assert.True(Offers.RejectRequest(1, Offers.CurrentOffer(other)));
        var line = Assert.Single(Said("turned down"));
        Assert.Contains("6.1 m", line);  // never "6 m" beside a limit of 6
        Assert.Contains("RangeMeters", line);
        Assert.Contains("fox", line);
        // another prompt of the same mod has a line of its own, with its words
        Assert.True(As(mod, () => Offers.Remove(new EntityId(other))));
        Run(3);
        As(mod, () => Offers.Add(new EntityId(other), "Feed", 0, _ => { }, new OfferOptions { RangeMeters = 4 }));
        Run(3);
        Assert.True(Offers.RejectRequest(1, Offers.CurrentOffer(other)));
        Assert.Equal(2, Said("turned down").Length);
        Assert.Single(Said("\"Feed\""));
    }

    [Fact]
    public void An_entitys_own_range_check_is_nothing_to_warn_about()
    {
        // The game's own templates have 100 there. It lights the offer from farther off, but shows it only at the body.
        _w.Entities[Creature][Offers.CheckPlayerInRange] = [100];
        Add(NewMod("giant"), 4);
        Run(40);
        Assert.Empty(Said("offer on entity"));
    }

    [Theory]
    [InlineData(0, 36)]
    [InlineData(1, 5)]
    [InlineData(251, 255)]
    [InlineData(255, 255)]
    public void The_games_own_number_is_the_range_and_its_margin(byte range, byte written)
    {
        Add(NewMod("a"), range);
        Run(2);
        Assert.Equal([written], _w.Entities[Creature][Offers.CheckPlayerInRange]);
    }
}

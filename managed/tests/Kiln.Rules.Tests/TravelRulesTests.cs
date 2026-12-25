// SPDX-License-Identifier: MIT
// The four travel rules (PlayerRules.TravelFromShroud and the other three, since 1.0): how they combine, what the server's
// limits and a build without the hooks take away, and what is written to kiln.world.travel and told to the player's game.
using Xunit;

namespace Kiln.Rules.Tests;

public sealed class TravelRulesTests : IDisposable
{
    private static readonly EntityId P = new(3);

    private static readonly PlayerRules All = new()
    {
        TravelFromShroud = true, TravelWhileFalling = true, TravelWhileGliding = true, TravelUnderWater = true,
    };

    private sealed class Fake : RulesTravel.IGame
    {
        public readonly List<string> Calls = new();
        public bool Seated;
        public bool Grant(EntityId player, uint grants) { Calls.Add($"grant {grants}"); return true; }
        public bool Mounted(EntityId player) { Calls.Add("mounted?"); return Seated; }
        public bool Tell(EntityId player, uint grants) { Calls.Add($"tell {grants}"); return true; }
    }

    private readonly Fake _game = new();

    public TravelRulesTests() => RulesTravel.GameOverride = _game;

    public void Dispose()
    {
        RulesTravel.GameOverride = null;
        RulesTravel.PartsOverride = null;
    }

    private static EffectiveRules Combined(params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), RulesLimits.Default);

    [Fact]
    public void RulesThatGrantNoTravelWriteAndReadNothing()
    {
        uint set = 0, told = 0;
        RulesTravel.PartsOverride = 0;  // would deny, if anything asked
        var rules = RulesTravel.Supported(Combined(new PlayerRules { FlyAnywhere = true }));
        RulesTravel.Step(P, rules, ref set, ref told);
        RulesTravel.Forget(P, ref set, ref told);
        Assert.Empty(rules.Denied);
        Assert.Empty(_game.Calls);
    }

    [Fact]
    public void EachSwitchIsItsOwnGrantAndNothingElse()
    {
        foreach (var (rules, grant) in new[]
        {
            (new PlayerRules { TravelFromShroud = true }, TravelNative.FromShroud),
            (new PlayerRules { TravelWhileFalling = true }, TravelNative.WhileFalling),
            (new PlayerRules { TravelWhileGliding = true }, TravelNative.WhileGliding),
            (new PlayerRules { TravelUnderWater = true }, TravelNative.UnderWater),
        })
        {
            var e = Combined(rules);
            Assert.False(e.IsDefault);
            Assert.Equal(grant, RulesTravel.GrantsOf(e));
            Assert.Contains("travel", e.ToString());
            Assert.Equal(rules, PlayerRules.FromJson(rules.ToJson()));
            Assert.Equal(rules, new PlayerRules().With(rules));
        }
    }

    [Fact]
    public void AnExplicitNoWinsAndRulesJsonHoldsEachBack()
    {
        Assert.Equal(0u, RulesTravel.GrantsOf(Combined(All, new PlayerRules
        {
            TravelFromShroud = false, TravelWhileFalling = false, TravelWhileGliding = false, TravelUnderWater = false,
        })));
        Assert.Equal(15u, RulesTravel.GrantsOf(Combined(All)));
        var policy = new RulesPolicy
        {
            AllowTravelFromShroud = false, AllowTravelWhileFalling = false, AllowTravelWhileGliding = false, AllowTravelUnderWater = false,
        };
        var held = policy.Limits.Hold(Combined(All));
        Assert.Equal(0u, RulesTravel.GrantsOf(held));
        Assert.Equal(["travelFromShroud", "travelWhileFalling", "travelWhileGliding", "travelUnderWater"], held.Denied);
    }

    [Fact]
    public void WhatTheBuildCannotDoStaysOffAndSaysSo()
    {
        var all = Combined(All);
        RulesTravel.PartsOverride = 0;
        var e = RulesTravel.Supported(all);
        Assert.Equal(0u, RulesTravel.GrantsOf(e));
        Assert.Equal(["travelUnavailable"], e.Denied);
        RulesTravel.PartsOverride = TravelNative.GrantPart;
        e = RulesTravel.Supported(all);
        Assert.Equal(TravelNative.FromShroud | TravelNative.WhileFalling | TravelNative.UnderWater, RulesTravel.GrantsOf(e));
        Assert.Equal(["travelWhileGlidingUnavailable"], e.Denied);
        RulesTravel.PartsOverride = TravelNative.GrantPart | TravelNative.GlidePart;
        Assert.Same(all, RulesTravel.Supported(all));
    }

    [Fact]
    public void APlayerOnACreatureIsToldNoneUntilTheyGetOff()  // each of the four switches
    {
        foreach (var (one, grant) in new[]
        {
            (new PlayerRules { TravelFromShroud = true }, 1u),
            (new PlayerRules { TravelWhileFalling = true }, 2u),
            (new PlayerRules { TravelUnderWater = true }, 4u),
            (new PlayerRules { TravelWhileGliding = true }, 8u),
        })
        {
            var rules = Combined(one);
            uint set = 0, told = 0;
            _game.Seated = false;
            _game.Calls.Clear();
            RulesTravel.Step(P, rules, ref set, ref told);
            Assert.Equal([$"grant {grant}", "mounted?", $"tell {grant}"], _game.Calls);
            _game.Calls.Clear();
            RulesTravel.Step(P, rules, ref set, ref told);  // nothing changed
            Assert.Equal(["mounted?"], _game.Calls);
            _game.Calls.Clear();
            _game.Seated = true;
            RulesTravel.Step(P, rules, ref set, ref told);
            Assert.Equal(["mounted?", "tell 0"], _game.Calls);
            _game.Calls.Clear();
            _game.Seated = false;
            RulesTravel.Step(P, rules, ref set, ref told);
            Assert.Equal(["mounted?", $"tell {grant}"], _game.Calls);
        }
    }

    [Fact]
    public void RulesTakenAwayAreTakenBackOnceAndThenNothingRuns()
    {
        uint set = 0, told = 0;
        RulesTravel.Step(P, Combined(new PlayerRules { TravelUnderWater = true }), ref set, ref told);
        _game.Calls.Clear();
        RulesTravel.Step(P, EffectiveRules.None(P), ref set, ref told);
        Assert.Equal(["grant 0", "tell 0"], _game.Calls);
        _game.Calls.Clear();
        RulesTravel.Step(P, EffectiveRules.None(P), ref set, ref told);
        Assert.Empty(_game.Calls);
    }

    [Fact]
    public void TheWaitIsTheServersGrantAndNoPlayersGameIsToldIt()
    {
        var rules = Combined(new PlayerRules { TravelWaitForGround = true });
        Assert.False(rules.IsDefault);
        Assert.Equal(TravelNative.WaitForGround, RulesTravel.GrantsOf(rules));
        Assert.Contains("travel waits for the ground", rules.ToString());
        var written = new PlayerRules { TravelWaitForGround = true };
        Assert.Equal(written, PlayerRules.FromJson(written.ToJson()));
        Assert.Equal(written, new PlayerRules().With(written));
        Assert.Equal(0u, RulesTravel.GrantsOf(Combined(written, new PlayerRules { TravelWaitForGround = false })));

        uint set = 0, told = 0;
        RulesTravel.Step(P, rules, ref set, ref told);
        RulesTravel.Step(P, rules, ref set, ref told);
        Assert.Equal(["grant 16"], _game.Calls);  // nobody is asked whether they ride, and nothing is told
        _game.Calls.Clear();
        RulesTravel.Step(P, EffectiveRules.None(P), ref set, ref told);
        Assert.Equal(["grant 0"], _game.Calls);
    }

    [Fact]
    public void TheWaitAndTheCheckSwitchesAreDeniedEachOnItsOwn()
    {
        var both = Combined(All, new PlayerRules { TravelWaitForGround = true });
        RulesTravel.PartsOverride = TravelNative.GrantPart | TravelNative.GlidePart;
        var e = RulesTravel.Supported(both);
        Assert.Equal(15u, RulesTravel.GrantsOf(e));
        Assert.Equal(["travelWaitForGroundUnavailable"], e.Denied);
        RulesTravel.PartsOverride = TravelNative.WaitPart | TravelNative.CastPart;
        e = RulesTravel.Supported(both);
        Assert.Equal(TravelNative.WaitForGround, RulesTravel.GrantsOf(e));
        Assert.Equal(["travelUnavailable"], e.Denied);
        // without the cast part nobody can tell a travel from a respawn, so nothing waits
        RulesTravel.PartsOverride = TravelNative.GrantPart | TravelNative.GlidePart | TravelNative.WaitPart;
        Assert.Equal(["travelWaitForGroundUnavailable"], RulesTravel.Supported(both).Denied);
        RulesTravel.PartsOverride = TravelNative.GrantPart | TravelNative.GlidePart | TravelNative.WaitPart | TravelNative.CastPart;
        Assert.Same(both, RulesTravel.Supported(both));
    }

    [Fact]
    public void Message5TakesTheTransportsPaddingAndNothingElse()
    {
        var w = new NetWriter();
        RulesTravel.Write(new(11), w);
        var body = w.ToArray();
        Assert.Equal(4, body.Length);
        for (var padding = 0; padding < 4; padding++)
        {
            var r = new NetReader([.. body, .. new byte[padding]]);
            Assert.Equal(11u, RulesTravel.Read(ref r).Grants);
        }
        foreach (var tail in new byte[][] { [1], [0, 0, 0, 0] })
            Assert.Throws<NetFormatException>(() =>
            {
                var r = new NetReader([.. body, .. tail]);
                RulesTravel.Read(ref r);
            });
    }
}

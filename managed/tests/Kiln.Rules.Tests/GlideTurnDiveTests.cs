// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>GlideSteerRule.TurnFactor and .DiveOnHeldForward (since 1.0): off unless a rule asks, how rule sets and the
/// native layers combine, validation and the warning, the native part both worlds get, kiln:rules message 0 and message 2
/// with older peers. What the two hooks do with the numbers is native
/// (native/services/rules/glide_input_hook_test.cpp).</summary>
public class GlideTurnDiveTests
{
    private static readonly EntityId P = new(7);

    private static EffectiveRules Combine(RulesLimits limits, params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), limits);

    private static EffectiveRules Combine(params PlayerRules[] sets) => Combine(RulesLimits.Default, sets);

    private static PlayerRules Steer(double? turn = null, bool dive = false) =>
        new() { GlideSteer = new() { TurnFactor = turn, DiveOnHeldForward = dive } };

    private static (float, uint) Values(RulesNative.Player p) => (p.GlideTurn, p.GlideOptions);

    [Fact]
    public void TheyAreOffUnlessARuleAsks()
    {
        Assert.Null(new GlideSteerRule().TurnFactor);
        Assert.False(new GlideSteerRule().DiveOnHeldForward);
        // (a set 1 does go out, as a value: ANativeOwnersValuesJoinTheManagedOnes; natively it asks for no hook)
        foreach (var rules in new[] { PlayerRules.Creative, Steer(), new PlayerRules { FallSpeed = 0.5 } })
        {
            var part = Combine(rules).Native;
            Assert.False(part.HasGlideTurn);
            Assert.False(part.HasGlideDive);
            Assert.Equal((0f, 0u), Values(RulesNative.Of(part)));
            Assert.DoesNotContain("turns x", Combine(rules).ToString());
        }
        Assert.Equal(136, Marshal.SizeOf<RulesNative.Player>());
        Assert.Equal(128, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.GlideTurn)));
        Assert.Equal(132, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.GlideOptions)));
    }

    [Fact]
    public void JsonLeavesThemOutWhenUnsetAndReadsThemBack()
    {
        // a preset file written before these members existed is still byte for byte what this version writes
        var plain = new PlayerRules { GlideSteer = new GlideSteerRule() }.ToJson();
        Assert.DoesNotContain("turnFactor", plain);
        Assert.DoesNotContain("diveOnHeldForward", plain);
        var set = Steer(1.5, true);
        Assert.Equal(set, PlayerRules.FromJson(set.ToJson()));
        Assert.Equal(Steer(), PlayerRules.FromJson("""{ "glideSteer": { "turnFactor": null } }"""));
    }

    [Fact]
    public void TheLargestFactorThatIsSetWinsAndAnySetCanAskForTheDive()
    {
        // a set that names no factor says nothing: a slower turn stands beside it
        Assert.Equal(0.5, Combine(Steer(0.5), Steer()).GlideSteer!.TurnFactor);
        var e = Combine(Steer(0.5), Steer(2), Steer(dive: true));
        Assert.Equal((2d, true), (e.GlideSteer!.TurnFactor!.Value, e.GlideSteer.DiveOnHeldForward));
        Assert.Equal((2f, RulesNative.GlideDiveOnHeld | RulesNative.GlideTurnSet), Values(RulesNative.Of(e.Native)));
        Assert.Contains("turns x2", e.ToString());
        Assert.Contains("a held forward dives", e.ToString());
        Assert.Contains("turn x2", e.Native.ToString());
        Assert.Null(Combine(Steer(), Steer(dive: true)).GlideSteer!.TurnFactor);
    }

    [Fact]
    public void OnlyWhatIsNoNumberIsRefusedAndZeroNegativeAndLargeGetOneWarning()
    {
        foreach (var bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Assert.Contains(Steer(bad).Problems(), p => p.StartsWith("glideSteer.turnFactor: "));
            Assert.Null(Combine(Steer(bad)).GlideSteer!.TurnFactor);
        }
        foreach (var odd in new[] { 0, -1, 100000, 1e300, -1e300 })
        {
            Assert.Empty(Steer(odd).Problems());
            Assert.Single(Steer(odd).Warnings());
            Assert.Equal(odd, Combine(Steer(odd)).GlideSteer!.TurnFactor);
            var (turn, options) = Values(RulesNative.Of(Combine(Steer(odd)).Native));
            Assert.Equal((float)Math.Clamp(odd, -float.MaxValue, float.MaxValue), turn);
            Assert.Equal(RulesNative.GlideTurnSet, options);  // a set 0 is told from none
        }
        foreach (var plain in new double?[] { null, 0.01, 1, 10 })
            Assert.Empty(Steer(plain).Warnings());
        Assert.Equal(0d, Combine(Steer(-1), Steer(0), Steer()).GlideSteer!.TurnFactor);
    }

    [Fact]
    public void AServerWithoutAHookTellsThePlayersGameNothingOfIt()
    {
        // the player's game has both hooks and does what message 0 says: a value this server cannot follow must not go out
        var on = Combine(Steer(2, true));
        var noTurn = RulesCrafting.Supported(on, uint.MaxValue, hooks2: RulesNative.Hook2GlideDive);
        Assert.Equal(((double?)null, true), (noTurn.GlideSteer!.TurnFactor, noTurn.GlideSteer.DiveOnHeldForward));
        Assert.Contains("glideTurnUnavailable", noTurn.Denied);
        Assert.DoesNotContain("glideDiveUnavailable", noTurn.Denied);
        Assert.False(noTurn.Native.HasGlideTurn);
        var noDive = RulesCrafting.Supported(on, uint.MaxValue, hooks2: RulesNative.Hook2GlideTurn);
        Assert.Equal(((double?)2, false), (noDive.GlideSteer!.TurnFactor, noDive.GlideSteer.DiveOnHeldForward));
        Assert.Equal(["glideDiveUnavailable"], noDive.Denied);
        Assert.False(noDive.Native.HasGlideDive);
        var neither = RulesCrafting.Supported(on, uint.MaxValue, hooks2: 0);
        Assert.Equal(GlideSteerRule.Default, neither.GlideSteer);  // it steers on, the game's way
        Assert.Same(neither, RulesCrafting.Supported(neither, uint.MaxValue, hooks2: 0));
        Assert.Same(on, RulesCrafting.Supported(on, uint.MaxValue, hooks2: RulesNative.Hook2GlideTurn | RulesNative.Hook2GlideDive));
        // without the steering itself that alone is said
        Assert.Equal(["glideSteerUnavailable"], RulesCrafting.Supported(on, 0, hooks2: 0).Denied);
        foreach (var nothing in new[] { Combine(Steer()), Combine(Steer(1)) })  // the game's rate needs no hook
            Assert.Same(nothing, RulesCrafting.Supported(nothing, uint.MaxValue, hooks2: 0));
    }

    [Fact]
    public void TheServersSwitchForSteeringTakesThemWithIt()
    {
        var e = Combine(RulesLimits.Default with { AllowGlideSteer = false }, Steer(2, true));
        Assert.Null(e.GlideSteer);
        Assert.False(e.Native.HasGlideTurn);
        Assert.False(e.Native.HasGlideDive);
    }

    [Fact]
    public void BothSidesGetTheSameNumbers()
    {
        foreach (var rules in new[] { Steer(2), Steer(dive: true), Steer(0.25, true), Steer(0), Steer(-1, true), Steer(1) })
        {
            var server = Combine(rules).Native;
            var bytes = Body(server);
            for (var padding = 0; padding < 4; padding++)
            {
                var reader = new NetReader(bytes.Concat(new byte[padding]).ToArray());
                var client = RulesNet.PartOf(RulesNet.ReadRules(ref reader));
                Assert.Equal(Values(RulesNative.Of(server)), Values(RulesNative.Of(client)));
                Assert.False(client.HasGlideShape);
                Assert.False(client.HasUpdrafts);
                Assert.False(client.HasAirJumps);
            }
        }
    }

    [Fact]
    public void MessageZeroCarriesThemLastAndAnOlderMessageHasNone()
    {
        var boost = new GlideBoostRule { MinSpeed = 8 };
        var shaped = Body(Combine(new PlayerRules { GlideBoost = boost, GlideSteer = new() }).Native);
        var both = Body(Combine(new PlayerRules { GlideBoost = boost, GlideSteer = new() { TurnFactor = 3, DiveOnHeldForward = true } }).Native);
        Assert.Equal(shaped.Length + 8, both.Length);
        Assert.Equal(shaped, both[..shaped.Length]);  // the new fields are last
        for (var padding = 0; padding < 4; padding++)
        {
            var old = new NetReader(shaped.Concat(new byte[padding]).ToArray());
            var part = RulesNet.PartOf(RulesNet.ReadRules(ref old));
            Assert.False(part.HasGlideTurn);
            Assert.False(part.HasGlideDive);
            Assert.Equal(8f, part.GlideMinSpeed);
        }
    }

    [Fact]
    public void AMessageWithATurnThatIsNoNumberCarriesNone()
    {
        var m = RulesNet.MessageOf(Combine(Steer(2, true)).Native) with { GlideTurn = float.NaN };
        var part = RulesNet.PartOf(m);
        Assert.False(part.HasGlideTurn);
        Assert.True(part.HasGlideDive);
        Assert.Equal((0f, RulesNative.GlideDiveOnHeld), Values(RulesNative.Of(part)));
    }

    [Fact]
    public void AGameWithoutKilnOrWithoutAHookKeepsTheGamesWay()
    {
        var part = Combine(Steer(2, true)).Native;
        var noTurn = part.WithoutGlideTurn;
        Assert.False(noTurn.HasGlideTurn);
        Assert.True(noTurn.HasGlideDive);
        Assert.NotEqual(0u, noTurn.Flags & RulesNative.GlideSteer);
        var noDive = part.WithoutGlideDive;
        Assert.True(noDive.HasGlideTurn);
        Assert.False(noDive.HasGlideDive);
        foreach (var vanilla in new[] { part.WithoutSteer, part.WithoutPredicted })
        {
            Assert.False(vanilla.HasGlideTurn);
            Assert.False(vanilla.HasGlideDive);
        }
    }

    [Fact]
    public void MessageTwoSaysWhichHooksTheGameHas()
    {
        Assert.Equal(RulesNet.FeatureGlideTurn, RulesNet.ClientFeatures(0, RulesNative.Hook2GlideTurn));
        Assert.Equal(RulesNet.FeatureGlideDive, RulesNet.ClientFeatures(0, RulesNative.Hook2GlideDive));
        var peer = Peer(963);
        try
        {
            Assert.False(RulesNet.GlideTurnReady(peer));
            Assert.False(RulesNet.GlideDiveReady(null));
            RulesNet.ClientHooksOf(peer, RulesNative.HookGlideSteer);  // a 33.x game: steering, neither of these
            Assert.False(RulesNet.GlideTurnReady(peer));
            Assert.False(RulesNet.GlideDiveReady(peer));
            RulesNet.ClientHooksOf(peer, RulesNative.HookGlideSteer, RulesNet.FeatureGlideTurn);
            Assert.True(RulesNet.GlideTurnReady(peer));
            Assert.False(RulesNet.GlideDiveReady(peer));
            RulesNet.ClientHooksOf(peer, RulesNative.HookGlideSteer, RulesNet.FeatureGlideDive);
            Assert.False(RulesNet.GlideTurnReady(peer));
            Assert.True(RulesNet.GlideDiveReady(peer));
            RulesNet.ClientHooksOf(peer, 0);  // it left
            Assert.False(RulesNet.GlideDiveReady(peer));
        }
        finally
        {
            RulesNet.ClientHooksOf(peer, 0);
        }
    }

    [Fact]
    public void ANativeOwnersValuesJoinTheManagedOnes()
    {
        var rules = Combine(Steer(0.5));
        var ext = new RulesInternalNative.External
        {
            PresentFlags = RulesNative.GlideSteer, FlagValues = RulesNative.GlideSteer,
            Values = new RulesNative.Player { Size = 136, GlideTurn = 3f, GlideOptions = RulesNative.GlideDiveOnHeld | RulesNative.GlideTurnSet },
        };
        var overlay = typeof(RulesRuntime).GetMethod("OverlayExternal", BindingFlags.NonPublic | BindingFlags.Static)!;
        var joined = (EffectiveRules)overlay.Invoke(null, [rules, new List<(RuleSet?, PlayerRules)>(), ext])!;
        Assert.Equal((3d, true), (joined.GlideSteer!.TurnFactor!.Value, joined.GlideSteer.DiveOnHeldForward));
        ext.Values = new RulesNative.Player { Size = 136 };  // an owner that only steers says nothing of either
        joined = (EffectiveRules)overlay.Invoke(null, [rules, new List<(RuleSet?, PlayerRules)>(), ext])!;
        Assert.Equal((0.5, false), (joined.GlideSteer!.TurnFactor!.Value, joined.GlideSteer.DiveOnHeldForward));
        // a set 1 is a value: it beats a native mod's 0.5, and the player's game is told, or it would turn at 0.5 there
        ext.Values = new RulesNative.Player { Size = 136, GlideTurn = 0.5f, GlideOptions = RulesNative.GlideTurnSet };
        joined = (EffectiveRules)overlay.Invoke(null, [Combine(Steer(1)), new List<(RuleSet?, PlayerRules)>(), ext])!;
        Assert.Equal(1d, joined.GlideSteer!.TurnFactor!.Value);
        Assert.Equal(1f, RulesNative.Of(Combine(Steer(1)).Native).GlideTurn);
        // a native mod's 0 is one too, beside a rule set that only steers
        ext.Values = new RulesNative.Player { Size = 136, GlideOptions = RulesNative.GlideTurnSet };
        joined = (EffectiveRules)overlay.Invoke(null, [Combine(Steer()), new List<(RuleSet?, PlayerRules)>(), ext])!;
        Assert.Equal(0d, joined.GlideSteer!.TurnFactor!.Value);
    }

    private static byte[] Body(RulesNativePart part)
    {
        var w = new NetWriter();
        RulesNet.WriteRules(RulesNet.MessageOf(part), w);
        return w.ToArray();
    }

    private static NetPeer Peer(uint id)
    {
        var p = (NetPeer)Activator.CreateInstance(typeof(NetPeer), BindingFlags.Instance | BindingFlags.NonPublic, null, [id], null)!;
        typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(p, NetPeerState.Ready);
        return p;
    }
}

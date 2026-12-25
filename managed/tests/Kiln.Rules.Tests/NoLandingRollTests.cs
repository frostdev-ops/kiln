// SPDX-License-Identifier: MIT
using System.Reflection;
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>No landing roll (PlayerRules.NoLandingRoll, since 1.0): the default, how rule sets combine, the native part
/// both worlds get, kiln:rules messages 0 and 2 with older and newer peers, the read-back where the server has no hook, and
/// the summary text. What the hooks do is native (native/services/rules/roll_hook_test.cpp).</summary>
public class NoLandingRollTests
{
    private static readonly EntityId P = new(7);

    private static EffectiveRules Combine(params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), RulesLimits.Default);

    [Fact]
    public void UnsetLeavesTheGamesRollAndSetsNothing()
    {
        var r = Combine(new PlayerRules { FallSpeed = 0.5 });
        Assert.False(r.NoLandingRoll);
        Assert.False(r.Native.HasNoLandingRoll);
        Assert.Equal(0u, r.Native.Flags & RulesNative.NoLandingRoll);
        Assert.False(RulesNativePart.Default.HasNoLandingRoll);
        Assert.Null(PlayerRules.Creative.NoLandingRoll);
        Assert.Equal(0u, RulesNative.Of(Combine().Native).Flags & RulesNative.NoLandingRoll);
    }

    [Fact]
    public void ItIsASwitchAsNoGliderIs()
    {
        var on = Combine(new PlayerRules { NoLandingRoll = true });
        Assert.True(on.NoLandingRoll);
        Assert.False(on.IsDefault);
        Assert.True(on.Native.HasNoLandingRoll);
        Assert.NotEqual(0u, on.Native.Flags & RulesNative.NoLandingRoll);
        // an explicit false from any rule set wins; null says nothing
        Assert.False(Combine(new PlayerRules { NoLandingRoll = true }, new PlayerRules { NoLandingRoll = false }).NoLandingRoll);
        Assert.True(Combine(new PlayerRules { NoLandingRoll = true }, new PlayerRules()).NoLandingRoll);
        Assert.False(Combine(new PlayerRules { NoLandingRoll = false }).NoLandingRoll);
        Assert.True(new PlayerRules { NoLandingRoll = false }.With(new PlayerRules { NoLandingRoll = true }).NoLandingRoll);
        Assert.True(new PlayerRules { NoLandingRoll = true }.With(new PlayerRules { FallSpeed = 0.5 }).NoLandingRoll);
        Assert.Empty(new PlayerRules { NoLandingRoll = true }.Problems());
    }

    [Fact]
    public void MessageZeroCarriesItInTheFlagsAndNothingElse()
    {
        var without = Body(Combine(new PlayerRules { FallSpeed = 0.5 }).Native);
        var with = Body(Combine(new PlayerRules { FallSpeed = 0.5, NoLandingRoll = true }).Native);
        Assert.Equal(without.Length, with.Length);
        var reader = new NetReader(with);
        var back = RulesNet.PartOf(RulesNet.ReadRules(ref reader));
        Assert.True(back.HasNoLandingRoll);
        Assert.Equal(0.5f, back.FallSpeed);
        for (var padding = 1; padding < 4; padding++)
        {
            var padded = new NetReader(with.Concat(new byte[padding]).ToArray());
            Assert.True(RulesNet.PartOf(RulesNet.ReadRules(ref padded)).HasNoLandingRoll);
        }
        // both sides give the hooks the same bit
        Assert.Equal(RulesNative.Of(Combine(new PlayerRules { NoLandingRoll = true }).Native).Flags & RulesNative.NoLandingRoll,
            RulesNative.Of(back).Flags & RulesNative.NoLandingRoll);
    }

    [Fact]
    public void AGameWithoutKilnOrWithoutTheHooksRolls()
    {
        var part = Combine(new PlayerRules { NoLandingRoll = true, FallSpeed = 0.5 }).Native;
        Assert.True(part.HasPredicted);
        Assert.False(part.WithoutPredicted.HasNoLandingRoll);
        var without = part.WithoutNoLandingRoll;
        Assert.False(without.HasNoLandingRoll);
        Assert.Equal(0.5f, without.FallSpeed);
        Assert.True(Combine(new PlayerRules { NoLandingRoll = true }).Native.HasPredicted);
    }

    [Fact]
    public void MessageTwoSaysTheGameHasTheHooks()
    {
        Assert.Equal(RulesNet.FeatureLandingRoll, RulesNet.ClientFeatures(0, RulesNative.Hook2LandingRoll));
        Assert.Equal(RulesNet.FeatureUpdrafts | RulesNet.FeatureLandingRoll,
            RulesNet.ClientFeatures(0, RulesNative.Hook2Updrafts | RulesNative.Hook2LandingRoll));
        var peer = Peer(962);
        try
        {
            Assert.False(RulesNet.LandingRollReady(peer));
            Assert.False(RulesNet.LandingRollReady(null));
            RulesNet.ClientHooksOf(peer, RulesNative.HookFallSpeed);  // a 33.x game
            Assert.False(RulesNet.LandingRollReady(peer));
            RulesNet.ClientHooksOf(peer, 0, RulesNet.FeatureLandingRoll);
            Assert.True(RulesNet.LandingRollReady(peer));
            Assert.False(RulesNet.UpdraftsReady(peer));
            RulesNet.ClientHooksOf(peer, 0, RulesNet.FeatureUpdrafts);  // its hooks went
            Assert.False(RulesNet.LandingRollReady(peer));
        }
        finally
        {
            RulesNet.ClientHooksOf(peer, 0);
        }
    }

    [Fact]
    public void WithoutTheServersHookTheReadBackSaysSo()
    {
        var on = Combine(new PlayerRules { NoLandingRoll = true });
        var off = RulesCrafting.Supported(on, uint.MaxValue, hooks2: RulesNative.Hook2Updrafts);
        Assert.False(off.NoLandingRoll);
        Assert.Contains("noLandingRollUnavailable", off.Denied);
        Assert.False(off.Native.HasNoLandingRoll);
        Assert.Same(on, RulesCrafting.Supported(on, uint.MaxValue, hooks2: RulesNative.Hook2LandingRoll));
    }

    [Fact]
    public void TheSummaryNamesIt()
    {
        Assert.Equal("no landing roll", Combine(new PlayerRules { NoLandingRoll = true }).ToString());
        Assert.Contains("no landing roll", Combine(new PlayerRules { NoLandingRoll = true }).Native.ToString());
        Assert.DoesNotContain("landing roll", Combine(new PlayerRules { FallSpeed = 0.5 }).Native.ToString());
    }

    [Fact]
    public void TheCapabilityIsListed() => Assert.Contains("rules.landing_roll", RulesCaps.Features);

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

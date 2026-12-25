// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>The glider boost's shape (GlideBoostRule.MinSpeed, DiveThrust, DiveMaxSpeed, since 1.0): the default, how rule
/// sets combine, validation and warnings, the server's limits, the boost strength, the native part both worlds get,
/// kiln:rules message 0 and message 2 with older and newer peers. What the glide step does with the numbers is native
/// (native/services/rules/glide_math_test.cpp).</summary>
public class GlideShapeTests
{
    private static readonly EntityId P = new(7);

    private static EffectiveRules Combine(RulesLimits limits, params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), limits);

    private static EffectiveRules Combine(params PlayerRules[] sets) => Combine(RulesLimits.Default, sets);

    private static PlayerRules Shaped(double minSpeed = 0, double thrust = 0, double top = 0) =>
        new() { GlideBoost = GlideBoostRule.Default with { MinSpeed = minSpeed, DiveThrust = thrust, DiveMaxSpeed = top } };

    private static (float, float, float) Shape(RulesNative.Player p) => (p.GlideMinSpeed, p.GlideDiveThrust, p.GlideDiveMax);

    [Fact]
    public void ABoostThatNeverSetsThemIsAsBefore()
    {
        Assert.Equal((0d, 0d, 0d), (GlideBoostRule.Default.MinSpeed, GlideBoostRule.Default.DiveThrust, GlideBoostRule.Default.DiveMaxSpeed));
        foreach (var rules in new[] { PlayerRules.Creative, Shaped(), new PlayerRules { FallSpeed = 0.5 } })
        {
            var part = Combine(rules).Native;
            Assert.False(part.HasGlideShape);
            Assert.Equal((0f, 0f, 0f), Shape(RulesNative.Of(part)));
        }
        Assert.Equal(128, Marshal.SizeOf<RulesNative.Player>());
        Assert.Equal(112, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.GlideMinSpeed)));
        Assert.Equal(116, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.GlideDiveThrust)));
        Assert.Equal(120, (int)Marshal.OffsetOf<RulesNative.Player>(nameof(RulesNative.Player.GlideDiveMax)));
    }

    [Fact]
    public void JsonLeavesThemOutAtTheirDefaultsAndReadsThemBack()
    {
        // a preset file written before these members existed is still byte for byte what this version writes
        var plain = new PlayerRules { GlideBoost = new GlideBoostRule(), GlideSteer = new GlideSteerRule() }.ToJson();
        foreach (var name in new[] { "minSpeed", "diveThrust", "diveMaxSpeed", "pullUpFactor" })
            Assert.DoesNotContain("\"" + name + "\"", plain);
        var set = new PlayerRules
        {
            GlideBoost = new GlideBoostRule { MinSpeed = 8, DiveThrust = 12, DiveMaxSpeed = 60 },
            GlideSteer = new GlideSteerRule { PullUpFactor = 2 },
        };
        Assert.Equal(set, PlayerRules.FromJson(set.ToJson()));
    }

    [Fact]
    public void OfEachValueTheLargestWins()
    {
        var e = Combine(Shaped(8, 4), Shaped(14, top: 40), Shaped(11, 9, 50), new PlayerRules { GlideBoost = GlideBoostRule.Default });
        Assert.Equal((14d, 9d, 50d), (e.GlideBoost!.MinSpeed, e.GlideBoost.DiveThrust, e.GlideBoost.DiveMaxSpeed));
        Assert.Equal((14f, 9f, 50f), Shape(RulesNative.Of(e.Native)));
        Assert.True(e.Native.HasGlide);
        Assert.Contains("at least 14 m/s", e.ToString());
        Assert.Contains("glide at least 14 m/s", e.Native.ToString());
        Assert.DoesNotContain("at least", Combine(Shaped()).ToString());
    }

    [Fact]
    public void NotANumberAndNegativeAreRefusedAndALargeNumberIsOnlyAWarning()
    {
        foreach (var bad in new[] { -1, double.NaN })
        {
            Assert.Contains(Shaped(minSpeed: bad).Problems(), p => p.StartsWith("glideBoost.minSpeed: "));
            Assert.Contains(Shaped(thrust: bad).Problems(), p => p.StartsWith("glideBoost.diveThrust: "));
            Assert.Contains(Shaped(top: bad).Problems(), p => p.StartsWith("glideBoost.diveMaxSpeed: "));
        }
        var huge = Shaped(100000, 100000, 100000);
        Assert.Empty(huge.Problems());
        Assert.Equal(3, huge.Warnings().Count());
        Assert.Empty(Shaped(120, 100, 120).Warnings());
        Assert.Empty(new PlayerRules().Warnings());
    }

    [Fact]
    public void TheServersMaxGlideSpeedHoldsTheTwoSpeeds()
    {
        var e = Combine(Shaped(100, 30, 100));  // maxGlideSpeed 60 is the default
        Assert.Equal((60d, 30d, 60d), (e.GlideBoost!.MinSpeed, e.GlideBoost.DiveThrust, e.GlideBoost.DiveMaxSpeed));
        var more = Combine(RulesLimits.Default with { MaxGlideSpeed = 120 }, Shaped(100, 30, 100));
        Assert.Equal((100d, 100d), (more.GlideBoost!.MinSpeed, more.GlideBoost.DiveMaxSpeed));
        var none = Combine(RulesLimits.Default with { AllowGlideBoost = false }, Shaped(100, 30, 100));
        Assert.Null(none.GlideBoost);
        Assert.False(none.Native.HasGlideShape);
    }

    [Fact]
    public void TheBoostStrengthMultipliesThem()
    {
        var doubled = (GlideBoostRule.Default with { MinSpeed = 10, DiveThrust = 3, DiveMaxSpeed = 20, Strength = 2 }).Strengthened();
        Assert.Equal((20d, 6d, 40d), (doubled.MinSpeed, doubled.DiveThrust, doubled.DiveMaxSpeed));
        var unset = (GlideBoostRule.Default with { Strength = 50 }).Strengthened();
        Assert.Equal((0d, 0d, 0d), (unset.MinSpeed, unset.DiveThrust, unset.DiveMaxSpeed));
    }

    [Fact]
    public void MessageZeroAppendsThemLastAndOnlyWhenARuleHasThem()
    {
        var without = Body(Combine(Shaped()).Native);
        var with = Body(Combine(Shaped(12, 8, 40)).Native);
        // altar flags, protected teleport id, the flight speeds, the two jump fields and the updrafts keep their places
        Assert.Equal(without.Length + 44, with.Length);
        var lifts = Body(Combine(Shaped(), new PlayerRules { UpdraftsPerFlight = 3 }).Native);
        Assert.Equal(lifts.Length + 16, with.Length);
        for (var padding = 0; padding < 4; padding++)
        {
            var reader = new NetReader(with.Concat(new byte[padding]).ToArray());
            var part = RulesNet.PartOf(RulesNet.ReadRules(ref reader));
            Assert.Equal((12f, 8f, 40f), (part.GlideMinSpeed, part.GlideDiveThrust, part.GlideDiveMax));
            Assert.Equal(0u, part.Flags & RulesNative.Updrafts);
            Assert.False(part.HasUpdrafts);
            Assert.False(part.HasAirJumps);
            // an older server's message ends before them: none
            foreach (var older in new[] { without, lifts })
            {
                var old = new NetReader(older.Concat(new byte[padding]).ToArray());
                Assert.False(RulesNet.PartOf(RulesNet.ReadRules(ref old)).HasGlideShape);
            }
        }
        var both = new NetReader(Body(Combine(Shaped(12), new PlayerRules { UpdraftsPerFlight = 3 }).Native));
        var back = RulesNet.PartOf(RulesNet.ReadRules(ref both));
        Assert.Equal((3, 12f), (back.Updrafts, back.GlideMinSpeed));
    }

    [Fact]
    public void BothSidesGiveTheGlideStepTheSameNumbers()
    {
        foreach (var (min, thrust, top) in new[] { (12d, 0d, 0d), (0d, 8d, 0d), (0d, 8d, 55d), (33.3, 100d, 60d) })
        {
            var server = Combine(Shaped(min, thrust, top)).Native;
            var reader = new NetReader(Body(server));
            var client = RulesNet.PartOf(RulesNet.ReadRules(ref reader));
            var a = RulesNative.Of(server);
            var b = RulesNative.Of(client);
            Assert.Equal(Shape(a), Shape(b));
            Assert.Equal((a.GlideThrust, a.GlideMaxSpeed, a.GlideCoast, a.GlideClimb), (b.GlideThrust, b.GlideMaxSpeed, b.GlideCoast, b.GlideClimb));
        }
    }

    [Fact]
    public void AGameWithoutKilnOrAnOlderKilnFliesWithoutThem()
    {
        var part = Combine(Shaped(12, 8, 40)).Native;
        Assert.True(part.HasPredicted);
        var older = part.WithoutGlideShape;  // an older Kiln: the boost, without its shape
        Assert.False(older.HasGlideShape);
        Assert.NotEqual(0u, older.Flags & RulesNative.GlideBoost);
        Assert.Equal(part.GlideMaxSpeed, older.GlideMaxSpeed);
        var vanilla = part.WithoutPredicted;
        Assert.False(vanilla.HasGlideShape);
        Assert.Equal(0u, vanilla.Flags & RulesNative.GlideBoost);
    }

    [Fact]
    public void MessageTwoSaysTheGameFliesThem()
    {
        Assert.Equal(RulesNet.FeatureGlideShape, RulesNet.ClientFeatures(RulesNative.HookGlide));
        Assert.Equal(0u, RulesNet.ClientFeatures(0));
        var peer = Peer(962);
        try
        {
            Assert.False(RulesNet.GlideShapeReady(peer));
            Assert.False(RulesNet.GlideShapeReady(null));
            RulesNet.ClientHooksOf(peer, RulesNative.HookFallSpeed);  // a 33.x game
            Assert.False(RulesNet.GlideShapeReady(peer));
            RulesNet.ClientHooksOf(peer, 0, RulesNet.FeatureGlideShape);
            Assert.True(RulesNet.GlideShapeReady(peer));
            RulesNet.ClientHooksOf(peer, 0);  // it left
            Assert.False(RulesNet.GlideShapeReady(peer));
        }
        finally
        {
            RulesNet.ClientHooksOf(peer, 0);
        }
    }

    private static PlayerRules Steer(double pullUp, double angle = 85) =>
        new() { GlideSteer = new() { MaxClimbAngle = angle, PullUpFactor = pullUp } };

    [Fact]
    public void ThePullUpFactorIsOneUnlessARuleSetsItAndTheLargestWins()
    {
        Assert.Equal(1, new GlideSteerRule().PullUpFactor);
        var plain = Combine(PlayerRules.Creative);
        Assert.Equal(1, plain.GlideSteer!.PullUpFactor);
        Assert.Equal(0f, RulesNative.Of(plain.Native).GlidePullUp);
        Assert.False(plain.Native.HasGlideShape);
        Assert.DoesNotContain("pulls up", plain.ToString());
        var two = Combine(Steer(2, 30), Steer(3, 20), new PlayerRules { GlideSteer = new() });
        Assert.Equal((85d, 3d), (two.GlideSteer!.MaxClimbAngle, two.GlideSteer.PullUpFactor));
        Assert.Equal(3f, RulesNative.Of(two.Native).GlidePullUp);
        Assert.Contains("pulls up x3", two.ToString());
        Assert.Equal(0.5, Combine(Steer(0.5)).GlideSteer!.PullUpFactor);  // slower than the game's is a rule too
        foreach (var bad in new[] { 0, -1, double.NaN, double.PositiveInfinity })
            Assert.Contains(Steer(bad).Problems(), p => p.StartsWith("glideSteer.pullUpFactor: "));
        Assert.Empty(Steer(1000).Problems());
    }

    [Fact]
    public void ThePullUpFactorTravelsAndGoesWithTheSteering()
    {
        var server = Combine(Steer(2.5)).Native;
        var bytes = Body(server);
        for (var padding = 0; padding < 4; padding++)
        {
            var reader = new NetReader(bytes.Concat(new byte[padding]).ToArray());
            var client = RulesNet.PartOf(RulesNet.ReadRules(ref reader));
            Assert.Equal(2.5f, client.GlidePullUp);
            Assert.Equal(RulesNative.Of(server).GlidePullUp, RulesNative.Of(client).GlidePullUp);
        }
        Assert.Equal(0f, server.WithoutSteer.GlidePullUp);
        Assert.Equal(0f, server.WithoutGlideShape.GlidePullUp);
        Assert.NotEqual(0u, server.WithoutGlideShape.Flags & RulesNative.GlideSteer);  // an older Kiln steers at the game's rate
        Assert.Equal(0f, server.WithoutPredicted.GlidePullUp);
        Assert.Null(Combine(RulesLimits.Default with { AllowGlideSteer = false }, Steer(2.5)).GlideSteer);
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

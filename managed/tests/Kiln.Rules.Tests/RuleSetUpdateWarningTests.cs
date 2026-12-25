// SPDX-License-Identifier: MIT
extern alias rulesapi;
using System.Reflection;
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;
using RulesApi = rulesapi::Kiln.Rules;

namespace Kiln.Rules.Tests;

/// <summary>A value that is taken as asked but gets a line in the log (PlayerRules.Warnings) gets it from RuleSet.Update
/// as from Rules.Apply, once per member: a mod may update its set every tick.</summary>
public sealed class RuleSetUpdateWarningTests
{
    // Startup and rule state are process-wide: fresh service assemblies, as FlightPoseInEffectTests does.
    private sealed class StartupContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) => name.Name!.StartsWith("Kiln.", StringComparison.Ordinal)
            ? LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(typeof(RuleSetUpdateWarningTests).Assembly.Location)!, name.Name + ".dll"))
            : null;
    }

    [Fact]
    public void AnUpdateSaysItOnceForEachMember()
    {
        var context = new StartupContext();
        try
        {
            context.LoadFromAssemblyPath(typeof(RuleSetUpdateWarningTests).Assembly.Location)
                .GetType(typeof(RuleSetUpdateWarningScenario).FullName!)!.GetMethod(nameof(RuleSetUpdateWarningScenario.Run))!
                .Invoke(null, null);
        }
        catch (TargetInvocationException e) { Assert.Fail(e.InnerException!.ToString()); }
        finally { context.Unload(); }
    }
}

// This type runs only in StartupContext; do not touch the harness in the default load context.
public static class RuleSetUpdateWarningScenario
{
    public static void Run()
    {
        using var k = new KilnHarness();
        var ada = k.Players.Join("Ada");
        k.Step();
        using var set = k.Run(() => RulesApi.Apply(ada.Entity, new PlayerRules { AirJumps = 1 }));
        Assert.Empty(k.FindLogs("is taken as asked"));
        for (var speed = 200; speed < 210; speed++)
        {
            var rules = new PlayerRules { AirJumps = 1, AirJumpSpeed = speed };
            k.Run(() => set.Update(rules));
        }
        Assert.Single(k.FindLogs("airJumpSpeed: 200 m/s is taken as asked"));
        Assert.Single(k.FindLogs("is taken as asked"));
        // back to a usual value, and up again: said again
        k.Run(() => set.Update(new PlayerRules { AirJumps = 1, AirJumpSpeed = 8 }));
        k.Run(() => set.Update(new PlayerRules { AirJumps = 1, AirJumpSpeed = 300 }));
        Assert.Equal(2, k.FindLogs("is taken as asked").Count());
        // a member of its own is said on its own
        k.Run(() => set.Update(new PlayerRules
        {
            AirJumps = 1, AirJumpSpeed = 300, GlideBoost = new GlideBoostRule { MinSpeed = 100000 },
        }));
        Assert.Single(k.FindLogs("glideBoost.minSpeed: "));
        Assert.Equal(2, k.FindLogs("is taken as asked").Count());
    }
}

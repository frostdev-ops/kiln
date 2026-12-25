// SPDX-License-Identifier: MIT
// Build.CheckAltarPlacement's answer (since 1.0): how what was read becomes the reasons for and against a spot.
using System.Numerics;
using Xunit;

namespace Kiln.Terrain.Tests;

public sealed class AltarCheckTests
{
    private static readonly WorldPosition At = new(500, 100, 500);

    private static PlacementCheck Zones(PlacementZones refused = PlacementZones.None, string inhibit = "Strict", bool water = true) =>
        new() { Refused = refused, InhibitCheck = inhibit, RequiresAltarSlot = true, WaterAllowed = water };

    private static BaseLimits Limits(int have, int allowed) =>
        new(2, have, allowed, allowed, [new AltarSize(1, new Vector3(40, 40, 40))], [new AltarSize(1, new Vector3(40, 40, 40))]);

    private static PlayerBase Base(double x, uint altar) => new(new EntityId(altar), new(x, 100, 500), new Vector3(20, 20, 20), false);

    [Fact]
    public void NothingAgainstAFreeSpot()
    {
        var check = AltarRules.Judge(Zones(), At, null, false, false, Limits(1, 4), [], 4);
        Assert.Equal(AltarRefusal.None, check.Refused);
        Assert.Equal(AltarRefusal.None, check.Unknown);
        Assert.True(check.Allowed);
        Assert.Empty(check.OverlappingBases!);
        Assert.Equal("An altar may stand here", check.DisplayName);
    }

    [Fact]
    public void EveryReasonThatAppliesIsListed()
    {
        var zones = Zones(PlacementZones.NoBuild | PlacementZones.NoBuildStrict | PlacementZones.OutsidePlayableArea, water: false);
        var check = AltarRules.Judge(zones, At, null, true, true, Limits(4, 4), [], 4);
        Assert.Equal(AltarRefusal.OutsidePlayableArea | AltarRefusal.NoBuildZone | AltarRefusal.NpcNoBuildZone | AltarRefusal.Shroud |
                     AltarRefusal.Water | AltarRefusal.AltarLimit, check.Refused);
        Assert.Equal(AltarRefusal.None, check.Unknown);
        Assert.False(check.Allowed);
        foreach (var one in new[] { "playable area", "no-build zone", "NPC", "Shroud", "water", "limit" })
            Assert.Contains(one, check.DisplayName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WhatCannotBeReadIsNotCalledAllowed()
    {
        var check = AltarRules.Judge(Zones(water: false), At, null, null, null, null, null, null);
        Assert.Equal(AltarRefusal.None, check.Refused);
        Assert.Equal(AltarRefusal.Shroud | AltarRefusal.Water | AltarRefusal.AltarLimit, check.Unknown);
        Assert.Null(check.Allowed);
        Assert.Null(check.OverlappingBases);
        Assert.StartsWith("Not known: ", check.DisplayName);

        // a known reason decides, whatever else is unknown
        Assert.False(AltarRules.Judge(Zones(PlacementZones.NoBuild), At, null, null, false, Limits(0, 1), [], 1).Allowed);
    }

    [Theory]
    [InlineData("None")]
    [InlineData("Lenient")]
    public void AnItemTheGameDoesNotRefuseInTheShroud(string inhibit)
    {
        var check = AltarRules.Judge(Zones(inhibit: inhibit), At, null, true, false, Limits(0, 1), [], 1);
        Assert.True(check.Allowed);
    }

    [Fact]
    public void BasesTheNewZoneWouldMeetAreListedAndNotRefused()
    {
        // half sizes 20 and 20: centres 40 m apart still touch, 41 m do not
        var check = AltarRules.Judge(Zones(), At, null, false, false, Limits(2, 4), [Base(540, 7), Base(541, 8), Base(470, 9)], 4);
        Assert.Equal(new uint[] { 7, 9 }, check.OverlappingBases!.Select(b => b.Altar.Value));
        Assert.True(check.Allowed);
    }

    [Theory]
    [InlineData(16, 40, 16, false)]    // the table says 40, the game stops at its own 16
    [InlineData(15, 40, 16, true)]
    [InlineData(20, 40, 40, true)]     // a mod raised that 16 too
    [InlineData(3, 4, 2, false)]       // a mod's own answer below the table's
    [InlineData(15, 40, null, true)]   // the game could not be asked
    [InlineData(16, 40, null, null)]
    [InlineData(40, 40, null, false)]
    public void TheLimitIsTheOneTheGameAnswers(int have, int table, int? game, bool? may)
    {
        var check = AltarRules.Judge(Zones(), At, null, false, false, Limits(have, table), [], game);
        Assert.Equal(may, check.Allowed);
        Assert.Equal(game, check.AltarLimit);
        Assert.Equal(may == false ? AltarRefusal.AltarLimit : AltarRefusal.None, check.Refused);
        Assert.Equal(may is null ? AltarRefusal.AltarLimit : AltarRefusal.None, check.Unknown);
    }
}

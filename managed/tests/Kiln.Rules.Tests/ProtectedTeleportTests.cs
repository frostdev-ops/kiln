// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Rules.Tests;

// ProtectedTeleport (0.2.0-dev.32.17, GitHub #183): the trip's decisions step by step (ProtectedTripTrack), the wire
// (the trip id in message 0, the landing report, message 3), the client's ready count, the options' ranges, the
// capability's reasons and the result's shape.
public sealed class ProtectedTeleportTests
{
    private const uint Id = 7;
    private const uint Both = RulesNative.HookNoGlider | RulesNative.HookFallSpeed;
    private const uint Known = RulesNative.LandingReadyKnown | RulesNative.LandingTeleportsKnown;
    private const uint Ready = Known | RulesNative.LandingReady;

    private static readonly EntityId P = new(3);

    private static LandingRead Server(uint teleports, bool ready = false, bool protect = true, uint hooks = Both) =>
        new(ready ? Ready : Known, teleports, hooks, protect ? RulesNative.NoGlider : 0, protect ? 0f : 1f);

    private static RulesNet.LandingReport Client(uint teleports, bool ready = false, uint steps = 0, bool protect = true, uint trip = Id) =>
        new(trip, ready ? Ready : Known, teleports, Both, protect ? RulesNative.NoGlider : 0, protect ? 0f : 1f, steps);

    private static TripView View(double t, LandingRead? server, RulesNet.LandingReport? client = null, bool grounded = false,
        TeleportResult? moved = null, bool present = true, bool dead = false, bool protection = true) =>
        new(t, present, dead, protection, server, client, grounded, moved);

    private static TeleportResult Moved => new(TeleportStatus.Moved, P, new WorldPosition(1, 2, 3), new WorldPosition(1, 2, 3), 0,
        TeleportFlags.None, 3, "");

    private static ProtectedTripTrack Track(bool client = true, ProtectedTeleportOptions? o = null) =>
        new(Id, o ?? ProtectedTeleportOptions.Default, client);

    // Protected on both sides at t=0: the track asks for the move; the move lands at t=0.1 (the count 5 -> 6).
    private static ProtectedTripTrack Moving(bool client = true, ProtectedTeleportOptions? o = null)
    {
        var k = Track(client, o);
        Assert.Equal(TripAction.Move, k.Step(View(0, Server(5), client ? Client(40) : null)).Action);
        Assert.Equal(ProtectedTripPhase.Moving, k.Phase);
        Assert.Equal(TripAction.None, k.Step(View(0.05, Server(5), client ? Client(40) : null)).Action);
        Assert.Equal(TripAction.None, k.Step(View(0.1, Server(6), client ? Client(40) : null, moved: Moved)).Action);
        Assert.Equal(ProtectedTripPhase.Streaming, k.Phase);
        return k;
    }

    // Streams the ground ready on both sides from t: returns the step that left Streaming.
    private static TripStep ReadyBoth(ProtectedTripTrack k, ref double t, uint serverCount = 6, uint clientCount = 41)
    {
        TripStep s = default;
        for (var i = 0; i < ProtectedTripTrack.ServerReadySteps; i++, t += 0.04)
            s = k.Step(View(t, Server(serverCount, ready: true), Client(clientCount, ready: true, steps: RulesNet.ReportedReadySteps)));
        return s;
    }

    [Fact]
    public void ALandingWaitsForTheProtectionTheGroundOnBothSidesThenTheGroundThenSettles()
    {
        var k = Track();
        // the server's hooks have the rules, the player's game has not reported this trip yet: nothing moves
        Assert.Equal(TripAction.None, k.Step(View(0, Server(5))).Action);
        Assert.Equal(TripAction.None, k.Step(View(0.1, Server(5), Client(40, trip: 6))).Action);  // another trip's report
        Assert.Equal(TripAction.None, k.Step(View(0.2, Server(5), Client(40, protect: false))).Action);  // not applied there yet
        Assert.Equal(TripAction.None, k.Step(View(0.3, Server(5, hooks: RulesNative.HookNoGlider), Client(40))).Action);  // a hook not placed
        Assert.Equal(TripAction.Move, k.Step(View(0.4, Server(5), Client(40))).Action);
        Assert.Equal(TripAction.None, k.Step(View(0.5, Server(6), Client(40), moved: Moved)).Action);
        Assert.Equal(ProtectedTripPhase.Streaming, k.Phase);
        // the server's ground is ready but the player's game has not seen the teleport: no landing yet
        var t = 0.6;
        for (var i = 0; i < 30; i++, t += 0.04)
            Assert.Equal(TripAction.None, k.Step(View(t, Server(6, ready: true), Client(40, ready: true, steps: 30))).Action);
        // it saw it, but not ready long enough
        Assert.Equal(TripAction.None, k.Step(View(t, Server(6, ready: true), Client(41, ready: true, steps: 29))).Action);
        Assert.Equal(TripAction.Restore, k.Step(View(t + 0.04, Server(6, ready: true), Client(41, ready: true, steps: 30))).Action);
        Assert.Equal(ProtectedTripPhase.Landing, k.Phase);
        Assert.True(k.ClientConfirmed);
        // the fall is the game's again: not grounded, then grounded steps in a row (one gap starts over)
        t += 0.1;
        Assert.Equal(TripAction.None, k.Step(View(t, Server(6, ready: true, protect: false), grounded: true)).Action);
        Assert.Equal(TripAction.None, k.Step(View(t += 0.04, Server(6, ready: true, protect: false), grounded: false)).Action);
        for (var i = 0; i < ProtectedTripTrack.GroundedSteps - 1; i++)
            Assert.Equal(TripAction.None, k.Step(View(t += 0.04, Server(6, protect: false), grounded: true)).Action);
        Assert.Equal(ProtectedTripPhase.Landing, k.Phase);
        Assert.Equal(TripAction.None, k.Step(View(t += 0.04, Server(6, protect: false), grounded: true)).Action);
        Assert.Equal(ProtectedTripPhase.Settling, k.Phase);
        Assert.Equal(TripAction.None, k.Step(View(t + 1.9, Server(6, protect: false), grounded: true)).Action);
        var end = k.Step(View(t + 2.0, Server(6, protect: false), grounded: true));
        Assert.Equal(new TripStep(TripAction.End, ProtectedTeleportOutcome.Landed, ""), end);
        Assert.Equal(ProtectedTripPhase.Ended, k.Phase);
        Assert.Equal(TripStep.Wait, k.Step(View(t + 3, null, present: false)));  // ended: nothing more
    }

    // The ground must hold for about half a second, also on a server that makes 60 steps a second.
    [Fact]
    public void AtSixtyStepsASecondTheGroundStillHoldsForNearlyHalfASecond()
    {
        var k = Moving(client: false);
        var restored = double.NaN;
        for (var t = 0.2; t < 1.5 && double.IsNaN(restored); t += 1.0 / 60)
            if (k.Step(View(t, Server(6, ready: true))).Action == TripAction.Restore) restored = t;
        Assert.InRange(restored - 0.2, 0.399, 0.42);
        var from = restored + 0.1;
        var settling = double.NaN;
        for (var t = from; t < from + 1.5 && double.IsNaN(settling); t += 1.0 / 60)
        {
            k.Step(View(t, Server(6, protect: false), grounded: true));
            if (k.Phase == ProtectedTripPhase.Settling) settling = t;
        }
        Assert.InRange(settling - from, 0.399, 0.42);
    }

    [Fact]
    public void UnconfirmedProtectionRefusesAfterTheConfirmTimeoutWithTheMissingPartNamed()
    {
        var k = Track();
        Assert.Equal(TripAction.None, k.Step(View(9.9, Server(5))).Action);
        var s = k.Step(View(10, Server(5)));
        Assert.Equal(ProtectedTeleportOutcome.Refused, s.Outcome);
        Assert.Contains("did not report", s.Reason);

        k = Track();
        s = k.Step(View(10, Server(5, hooks: RulesNative.HookNoGlider), Client(40)));
        Assert.Equal(ProtectedTeleportOutcome.Refused, s.Outcome);
        Assert.Contains("the fall-speed hook not placed", s.Reason);

        k = Track();
        s = k.Step(View(10, Server(5), Client(40, protect: false)));
        Assert.Contains("the player's game: NoGlider not applied, fall speed x1, not 0", s.Reason);

        k = Track();
        s = k.Step(View(10, null, Client(40)));
        Assert.Contains("the server cannot read the player's landing", s.Reason);

        k = Track();
        var noCount = new RulesNet.LandingReport(Id, RulesNative.LandingReadyKnown, 0, Both, RulesNative.NoGlider, 0f, 0);
        Assert.Equal(TripAction.None, k.Step(View(0, Server(5), noCount)).Action);  // a game that cannot count teleports never confirms
        Assert.Contains("cannot read its teleport count", k.Step(View(10, Server(5), noCount)).Reason);
    }

    [Fact]
    public void TheDestinationNotLoadingBringsThePlayerBackProtectedAndRecovers()
    {
        var k = Moving();
        var t = 0.2;
        for (; t < 30; t += 0.5)
            Assert.Equal(TripAction.None, k.Step(View(t, Server(6, ready: false), Client(41, ready: true, steps: 30))).Action);
        // 30 s after the move (t = 0.1): back to the start, protected again first
        var back = k.Step(View(30.2, Server(6, ready: false), Client(41, ready: true, steps: 30)));
        Assert.Equal(TripAction.Reprotect, back.Action);
        Assert.True(k.Recovering);
        Assert.Equal(ProtectedTripPhase.Protecting, k.Phase);
        // the player's game still has the landing rules (fall speed 1): wait for it
        Assert.Equal(TripAction.None, k.Step(View(30.3, Server(6), Client(41, protect: false))).Action);
        Assert.Equal(TripAction.MoveBack, k.Step(View(30.4, Server(6), Client(41))).Action);
        Assert.Equal(TripAction.None, k.Step(View(30.5, Server(7), Client(41), moved: Moved)).Action);
        t = 30.6;
        Assert.Equal(TripAction.Restore, ReadyBoth(k, ref t, serverCount: 7, clientCount: 42).Action);
        Assert.False(k.ClientConfirmed is false && k.ClientReports is false);
        for (var i = 0; i < ProtectedTripTrack.GroundedSteps; i++) k.Step(View(t += 0.04, Server(7, protect: false), grounded: true));
        var end = k.Step(View(t + 2, Server(7, protect: false), grounded: true));
        Assert.Equal(ProtectedTeleportOutcome.Recovered, end.Outcome);
        Assert.Contains("did not load within 30 s", end.Reason);
        Assert.Contains("not ready", end.Reason);
        Assert.Contains("brought back to the start", end.Reason);
    }

    [Fact]
    public void WithoutRecoveryATimeoutEndsTheTripWhereThePlayerIs()
    {
        var k = Moving(o: ProtectedTeleportOptions.Default with { Recovery = ProtectedTeleportRecovery.None, Timeout = TimeSpan.FromSeconds(5) });
        Assert.Equal(TripAction.None, k.Step(View(5.0, Server(6, ready: true), Client(41, ready: true, steps: 3))).Action);
        var s = k.Step(View(5.1, Server(6, ready: true), Client(41, ready: true, steps: 3)));
        Assert.Equal(ProtectedTeleportOutcome.TimedOut, s.Outcome);
        Assert.Contains("did not load within 5 s", s.Reason);
        Assert.Contains("ready 3 of 30 steps", s.Reason);
    }

    [Fact]
    public void ARecoveryThatTimesOutToo_EndsTimedOutWithBothReasons()
    {
        var k = Moving();
        Assert.Equal(TripAction.Reprotect, k.Step(View(30.2, Server(6), Client(41))).Action);
        var s = k.Step(View(40.2, Server(6), null));
        Assert.Equal(ProtectedTeleportOutcome.TimedOut, s.Outcome);
        Assert.Contains("the way back could not be protected", s.Reason);
        Assert.Contains("did not load within 30 s", s.Reason);
    }

    [Fact]
    public void DeathLeavingAnotherTeleportAndALostProtectionEachEndTheTrip()
    {
        Assert.Equal(ProtectedTeleportOutcome.Died, Moving().Step(View(1, Server(6), dead: true)).Outcome);
        Assert.Equal(ProtectedTeleportOutcome.PlayerLeft, Moving().Step(View(1, Server(6), present: false)).Outcome);
        Assert.Equal(ProtectedTeleportOutcome.Interrupted, Moving().Step(View(1, Server(6), protection: false)).Outcome);
        var other = Moving().Step(View(1, Server(9), Client(41)));
        Assert.Equal(ProtectedTeleportOutcome.Interrupted, other.Outcome);
        Assert.Contains("another teleport", other.Reason);
        // before the move as well: someone else moved the player while the protection was being confirmed
        var k = Track();
        Assert.Equal(TripAction.None, k.Step(View(0, Server(5), null)).Action);
        Assert.Equal(ProtectedTeleportOutcome.Interrupted, k.Step(View(0.1, Server(6), null)).Outcome);
        // another rule set denies part of the protection while the ground loads
        var lost = Moving().Step(View(1, Server(6, protect: false), Client(41)));
        Assert.Equal(ProtectedTeleportOutcome.Interrupted, lost.Outcome);
        Assert.Contains("NoGlider not applied", lost.Reason);
    }

    [Fact]
    public void AFailedOrSilentMoveIsNotMoved()
    {
        var k = Track();
        Assert.Equal(TripAction.Move, k.Step(View(0, Server(5), Client(40))).Action);
        var failed = new TeleportResult(TeleportStatus.Failed, P, default, default, 0, TeleportFlags.None, 0, "entity is dead");
        var s = k.Step(View(0.1, Server(5), Client(40), moved: failed));
        Assert.Equal(ProtectedTeleportOutcome.NotMoved, s.Outcome);
        Assert.Contains("entity is dead", s.Reason);

        k = Track();
        k.Step(View(0, Server(5), Client(40)));
        Assert.Equal(TripAction.None, k.Step(View(19.9, Server(5), Client(40))).Action);
        Assert.Contains("did not answer", k.Step(View(20.1, Server(5), Client(40))).Reason);
    }

    [Fact]
    public void AnUnreadableServerStepAfterTheMoveKeepsTheProtectionAndWaits()
    {
        // the move succeeded but the server's read failed at that step: the player has moved, so the trip streams on
        // (protected), never NotMoved with the protection gone where the ground may not be loaded
        var k = Track();
        Assert.Equal(TripAction.Move, k.Step(View(0, Server(5), Client(40))).Action);
        Assert.Equal(TripAction.None, k.Step(View(0.1, null, Client(40), moved: Moved)).Action);
        Assert.Equal(ProtectedTripPhase.Streaming, k.Phase);
        // an unreadable step while streaming starts the server's ready count over, and does not end the trip
        var t = 0.2;
        for (var i = 0; i < ProtectedTripTrack.ServerReadySteps - 1; i++, t += 0.04)
            Assert.Equal(TripAction.None, k.Step(View(t, Server(6, ready: true), Client(41, ready: true, steps: 30))).Action);
        Assert.Equal(TripAction.None, k.Step(View(t, null, Client(41, ready: true, steps: 30))).Action);
        Assert.Equal(ProtectedTripPhase.Streaming, k.Phase);
        t += 0.04;
        Assert.Equal(TripAction.Restore, ReadyBoth(k, ref t).Action);
        // the count first read after the move is the trip's own: a later change is another teleport
        Assert.Equal(ProtectedTeleportOutcome.Interrupted, k.Step(View(t + 0.04, Server(7, protect: false))).Outcome);

        // unreadable to the end: the timeout recovers as for ground that did not load, and says the read failed
        k = Track();
        k.Step(View(0, Server(5), Client(40)));
        k.Step(View(0.1, Server(6), Client(40), moved: Moved));
        Assert.Equal(TripAction.None, k.Step(View(30, null, Client(41, ready: true, steps: 30))).Action);
        Assert.Equal(TripAction.Reprotect, k.Step(View(30.2, null, Client(41, ready: true, steps: 30))).Action);
        Assert.True(k.Recovering);
    }

    [Fact]
    public void ACharacterWithNoGameLandsOnTheServersReadsAlone()
    {
        var k = Moving(client: false);
        var t = 0.2;
        TripStep s = default;
        for (var i = 0; i < ProtectedTripTrack.ServerReadySteps; i++, t += 0.04) s = k.Step(View(t, Server(6, ready: true)));
        Assert.Equal(TripAction.Restore, s.Action);
        Assert.False(k.ClientConfirmed);
        // a single not-ready step starts the server's count over
        k = Moving(client: false);
        for (var i = 0; i < ProtectedTripTrack.ServerReadySteps - 1; i++) k.Step(View(0.2 + i * 0.04, Server(6, ready: true)));
        Assert.Equal(TripAction.None, k.Step(View(1, Server(6, ready: false))).Action);
        Assert.Equal(TripAction.None, k.Step(View(1.04, Server(6, ready: true))).Action);
        Assert.Equal(ProtectedTripPhase.Streaming, k.Phase);
    }

    [Fact]
    public void TheTripIdAppendsToTheRulesMessageAndOlderShapesStillRead()
    {
        var w = new NetWriter();
        RulesNet.WriteRules(RulesNet.MessageOf(RulesNativePart.Default with { Landing = 9 }), w);
        var body = w.ToArray();
        Assert.Equal(80, body.Length);  // 72 + the altar flags (0, to keep the place) + the trip id
        Assert.Equal(0u, BitConverter.ToUInt32(body, 72));
        Assert.Equal(9u, BitConverter.ToUInt32(body, 76));
        var r = new NetReader(body);
        Assert.Equal(9u, RulesNet.PartOf(RulesNet.ReadRules(ref r)).Landing);
        // no trip: the message is as before (an older client reads it unchanged), and a newer client reads 0
        w = new NetWriter();
        RulesNet.WriteRules(RulesNet.MessageOf(RulesNativePart.Default), w);
        Assert.Equal(72, w.ToArray().Length);
        for (var padding = 0; padding < 4; padding++)
        {
            var old = new NetReader(w.ToArray().Concat(new byte[padding]).ToArray());
            Assert.Equal(0u, RulesNet.ReadRules(ref old).Landing);
        }
        Assert.True((RulesNet.PredictedHooks & RulesNative.HookLanding) != 0);  // a game tells the server it reports
    }

    [Fact]
    public void TheLandingReportRoundTripsAndTheClientCountsReadyStepsSinceItsLastTeleport()
    {
        var sent = new RulesNet.LandingReport(Id, Ready, 41, Both, RulesNative.NoGlider, 0f, 12);
        var w = new NetWriter();
        RulesNet.WriteLandingReport(sent, w);
        Assert.Equal(28, w.ToArray().Length);
        var r = new NetReader(w.ToArray());
        Assert.Equal(sent, RulesNet.ReadLandingReport(ref r));

        uint last = 0, steps = 0;
        RulesNative.Landing L(uint flags, uint count) => new() { Flags = flags, Teleports = count, Hooks = Both, RulesFlags = 0, FallSpeed = 1 };
        Assert.Equal(1u, RulesNet.NextReport(Id, L(Ready, 40), ref last, ref steps).ReadySteps);  // a first count is a change
        Assert.Equal(2u, RulesNet.NextReport(Id, L(Ready, 40), ref last, ref steps).ReadySteps);
        Assert.Equal(0u, RulesNet.NextReport(Id, L(Known, 40), ref last, ref steps).ReadySteps);  // not ready
        Assert.Equal(1u, RulesNet.NextReport(Id, L(Ready, 40), ref last, ref steps).ReadySteps);
        Assert.Equal(1u, RulesNet.NextReport(Id, L(Ready, 41), ref last, ref steps).ReadySteps);  // teleported: from 1
        for (var i = 0; i < 50; i++) RulesNet.NextReport(Id, L(Ready, 41), ref last, ref steps);
        Assert.Equal(RulesNet.ReportedReadySteps, steps);  // held: the report stops changing
        var none = RulesNet.NextReport(Id, null, ref last, ref steps);
        Assert.Equal(new RulesNet.LandingReport(Id, 0, 0, 0, 0, 1f, 0), none);  // unreadable: reports nothing as known
        Assert.False(none.Read.TeleportsKnown || none.Read.ReadyKnown);
    }

    [Fact]
    public void OptionsOutOfRangeAndTargetsOutsideTheWorldAreProblems()
    {
        var o = ProtectedTeleportOptions.Default;
        var here = new WorldPosition(4000, 200, 4000);
        Assert.Null(ProtectedTrips.Problem(here, o));
        Assert.True(o.FindGround && o.Checkpoint && o.Settle == TimeSpan.FromSeconds(2) && o.Timeout == TimeSpan.FromSeconds(30) &&
                    o.Recovery == ProtectedTeleportRecovery.ReturnToStart);
        Assert.StartsWith("target", ProtectedTrips.Problem(new WorldPosition(double.NaN, 0, 0), o));
        Assert.StartsWith("target", ProtectedTrips.Problem(new WorldPosition(99999, 0, 0), o));
        Assert.Contains("Timeout", ProtectedTrips.Problem(here, o with { Timeout = TimeSpan.FromSeconds(4) }));
        Assert.Contains("Timeout", ProtectedTrips.Problem(here, o with { Timeout = TimeSpan.FromMinutes(3) }));
        Assert.Contains("Settle", ProtectedTrips.Problem(here, o with { Settle = TimeSpan.FromSeconds(-1) }));
        Assert.Contains("Settle", ProtectedTrips.Problem(here, o with { Settle = TimeSpan.FromSeconds(11) }));
        Assert.Contains("YawDegrees", ProtectedTrips.Problem(here, o with { YawDegrees = double.PositiveInfinity }));
        Assert.Contains("Recovery", ProtectedTrips.Problem(here, o with { Recovery = (ProtectedTeleportRecovery)5 }));
        Assert.Null(ProtectedTrips.Problem(here, o with { Settle = TimeSpan.Zero, Timeout = ProtectedTeleport.MaxTimeout }));
    }

    [Fact]
    public void TheCapabilityNamesEachMissingPiece()
    {
        const uint all = RulesNative.HookLanding | Both;
        Assert.Null(RulesCaps.ProtectedTeleportMissing(true, all, teleport: true, falls: true, states: true));
        Assert.Contains("older than 0.2.0-dev.32.17", RulesCaps.ProtectedTeleportMissing(false, Both, true, true, true));
        Assert.Contains("rules.landing", RulesCaps.ProtectedTeleportMissing(true, Both, true, true, true));
        Assert.Contains("rules.fall_speed", RulesCaps.ProtectedTeleportMissing(true, all & ~RulesNative.HookFallSpeed, true, true, true));
        Assert.Contains("rules.no_glider", RulesCaps.ProtectedTeleportMissing(true, all & ~RulesNative.HookNoGlider, true, true, true));
        Assert.Contains("combat.falls", RulesCaps.ProtectedTeleportMissing(true, all, true, false, true));
        Assert.Contains("world.teleport", RulesCaps.ProtectedTeleportMissing(true, all, false, true, true));
        Assert.Contains("kiln.playerstate", RulesCaps.ProtectedTeleportMissing(true, all, true, true, false));
        Assert.Contains("rules.landing", RulesCaps.Features);
        Assert.Equal("rules.protected_teleport", ProtectedTeleport.Capability);
    }

    [Fact]
    public void OnlyALandingIsOkAndEveryNameIsText()
    {
        var landed = new ProtectedTeleportResult(ProtectedTeleportOutcome.Landed, P, new WorldPosition(1, 2, 3), new WorldPosition(1, 2, 3), "",
            TimeSpan.FromSeconds(4), true);
        Assert.True(landed.Ok);
        Assert.Null(((IKilnResult)landed).Reason);
        Assert.Contains("landed", landed.DisplayName);
        foreach (var o in Enum.GetValues<ProtectedTeleportOutcome>().Where(o => o != ProtectedTeleportOutcome.Landed))
        {
            var r = landed with { Outcome = o, Reason = "why" };
            Assert.False(r.Ok);
            Assert.Equal("why", ((IKilnResult)r).Reason);
            Assert.Contains(o.ToString(), r.DisplayName);
        }
        var trip = new ProtectedTrip(Id, P, default, new WorldPosition(1, 2, 3), "mod");
        Assert.Contains("protected teleport 7", trip.DisplayName);
        Assert.Equal(trip.DisplayName, trip.ToString());
        trip.Move(ProtectedTripPhase.Streaming, recovering: true);
        Assert.Contains("recovering, Streaming", trip.DisplayName);
        Assert.True(trip.Finish(landed));
        Assert.False(trip.Abandon());  // a trip ends once
        Assert.Equal(ProtectedTripPhase.Ended, trip.Phase);
        Assert.Same(landed, trip.Completion.Result);
    }
}

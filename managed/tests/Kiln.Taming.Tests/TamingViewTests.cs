// SPDX-License-Identifier: MIT
// TAME-2: taming progress on the owner channel (kiln:taming v1, dossier 19e 5.4): each owner in game gets a bounded
// snapshot of their own attempts only (state, step, revision and challenge, time left, costs spent, held refunds), rate
// limited with a keepalive while attempts run and one empty snapshot when the last one is gone; a fresh session token per
// join; the client keeps the newest snapshot of the server's session and refuses an older or malformed one.
using Kiln;
using Xunit;
using static Kiln.TamingTests.TamingFixture;

namespace Kiln.TamingTests;

public sealed class TamingViewTests
{
    private static TamingAttemptView Sample(int spent = 1) => new()
    {
        Attempt = new TameAttemptId(Guid.NewGuid()), Definition = "mod-a:wolf", State = TamingState.Active, CompletedSteps = 1, TotalSteps = 3, NextStep = "feed",
        Revision = 4, StepChallenge = Guid.NewGuid(), TimeLeft = TimeSpan.FromSeconds(12.5), Target = 500, HeldRefunds = 2,
        Spent = Enumerable.Range(0, spent).Select(i => new TamingCostView(new ItemId(0xb59dfc2c), 2, i % 2 == 0 ? CostState.Committed : CostState.Uncertain)).ToArray(),
    };

    [Fact]
    public void A_view_round_trips_through_the_codec_and_a_bad_one_is_refused()
    {
        var a = Sample(3);
        var v = new TamingOwnerView(7, 0x1234, 9, [a]);
        var back = TamingViewCodec.Read(TamingViewCodec.Write(v), out var error)!;
        Assert.Null(error);
        Assert.Equal((7ul, 0x1234ul, 9ul), (back.WorldEpoch, back.CharacterSession, back.Sequence));
        var b = Assert.Single(back.Attempts);
        Assert.Equal(a with { Spent = [] }, b with { Spent = [] });
        Assert.Equal(a.Spent, b.Spent);
        var bytes = TamingViewCodec.Write(v);
        Assert.Null(TamingViewCodec.Read(bytes[..^1], out error));                        // truncated
        Assert.NotNull(error);
        bytes[0] = 3;                                                                    // (2 is kiln:taming v2 since displayname-reg)
        Assert.Null(TamingViewCodec.Read(bytes, out error));                              // another protocol
        Assert.Equal("protocol", error);
        Assert.Null(TamingViewCodec.Read(TamingViewCodec.Write(v with { CharacterSession = 0 }), out error));
        Assert.Throws<ArgumentException>(() => TamingViewCodec.Write(v with { Attempts = Enumerable.Range(0, 17).Select(_ => a).ToArray() }));
        Assert.Throws<ArgumentException>(() => TamingViewCodec.Write(v with { Attempts = [Sample(17)] }));
    }

    [Theory]
    [InlineData(TamingViewCodec.Protocol1)]
    [InlineData(TamingViewCodec.Protocol2)]
    public void The_transport_s_padding_does_not_change_a_view(byte protocol)
    {
        // kiln#448: the game's transport pads a one-frame message with zeros to a multiple of 4
        var bytes = TamingViewCodec.Write(new TamingOwnerView(7, 0x1234, 9, [Sample()]), protocol);
        for (var zeros = 1; zeros <= 3; zeros++)
        {
            var back = TamingViewCodec.Read([.. bytes, .. new byte[zeros]], out var why);
            Assert.Null(why);
            Assert.Equal(bytes, TamingViewCodec.Write(back!, protocol));
        }
        Assert.Null(TamingViewCodec.Read([.. bytes, 1], out var nonzero));
        Assert.Equal("trailing bytes", nonzero);
        Assert.Null(TamingViewCodec.Read([.. bytes, 0, 0, 0, 0], out var four));
        Assert.Equal("trailing bytes", four);
    }

    [Fact]
    public void A_mod_cannot_clear_costs_or_attempts_in_the_shared_owner_view()
    {
        var bytes = TamingViewCodec.Write(new TamingOwnerView(1, 5, 2, [Sample()]));
        var view = TamingViewCodec.Read(bytes, out _)!;
        var attempt = Assert.Single(view.Attempts);
        if (attempt.Spent is ICollection<TamingCostView> spent)
            Assert.Throws<NotSupportedException>(() => spent.Clear());
        if (view.Attempts is ICollection<TamingAttemptView> attempts)
            Assert.Throws<NotSupportedException>(() => attempts.Clear());
        Assert.Single(Assert.Single(view.Attempts).Spent);
    }

    [Fact]
    public void The_client_keeps_the_newest_snapshot_of_one_session_and_goes_stale_without_a_keepalive()
    {
        var c = new TamingViewCache();
        var v = new TamingOwnerView(1, 5, 2, [Sample()]);
        Assert.True(c.Accept(v, 0));
        Assert.False(c.Accept(v with { Sequence = 1 }, 0.1));                             // older
        Assert.False(c.Accept(v with { CharacterSession = 6, Sequence = 9 }, 0.2));       // another session while current
        Assert.True(c.Accept(v with { Sequence = 3 }, 0.3));
        Assert.True(c.Tick(3.4));
        Assert.Equal(TamingViewState.Stale, c.State);
        Assert.True(c.Accept(v with { CharacterSession = 6, Sequence = 1 }, 4));          // a new session once stale
        var empty = new TamingOwnerView(1, 6, 2, []);
        Assert.True(c.Accept(empty, 5));
        Assert.False(c.Tick(60));                                                        // nothing runs: no keepalive is owed
        Assert.True(c.Clear());
        Assert.Equal(TamingViewState.Disconnected, c.State);
    }

    [Fact]
    public void Each_owner_gets_their_own_attempts_rate_limited_kept_alive_and_cleared_once()
    {
        var f = new TamingFixture().With(Def(new FeedStep(Bait, 1), new FeedStep(Bait, 1)));
        var p = f.Begin().Progress!;
        var pub = new TamingViewPublisher { NewToken = () => 0xabc };
        var sent = new List<(PlayerRef To, TamingOwnerView View)>();
        var online = new List<(PlayerRef, ulong)> { (f.A, 5), (f.B, 6) };
        void Step(double now) => pub.Step(online, f.Engine.ViewsOf, 1, now, (o, b) =>
        {
            sent.Add((o, TamingViewCodec.Read(b, out _)!));
            return true;
        });
        Step(100);
        var (to, view) = Assert.Single(sent);                     // B has no attempt: nothing for B
        Assert.Equal(f.A, to);
        var mine = Assert.Single(view.Attempts);
        Assert.Equal((p.Id, "mod-a:wolf", TamingState.Active, 0, 2, "feed", p.Revision, p.StepChallenge), (mine.Attempt, mine.Definition, mine.State, mine.CompletedSteps, mine.TotalSteps, mine.NextStep, mine.Revision, mine.StepChallenge));
        Assert.Equal((0xabcul, 1ul), (view.CharacterSession, view.Sequence));
        Step(100.5);
        Assert.Single(sent);                                      // unchanged, keepalive not due
        Step(101.1);
        Assert.Equal(2, sent.Count);                              // the keepalive
        Assert.True(f.Advance(p, f.Stack(Bait)).Ok);
        Step(101.2);
        Assert.Equal(2, sent.Count);                              // changed, but within 0.2 s
        Step(101.35);
        Assert.Equal(3, sent.Count);
        Assert.Equal((1, 3ul), (sent[^1].View.Attempts[0].CompletedSteps, sent[^1].View.Sequence));
        Assert.Single(sent[^1].View.Attempts[0].Spent);
        // the attempt ends: shown ended for a few seconds, then one empty snapshot, then nothing
        p = f.Engine.Inspect(p.Id)!;
        Assert.True(Done(f.Engine.Cancel(f.A, p.Id, Token(p))).Ok);
        Step(102);
        Assert.Equal(TamingState.Canceled, sent[^1].View.Attempts[0].State);
        f.World.Now += 10;
        Step(112);
        Assert.Empty(sent[^1].View.Attempts);
        var count = sent.Count;
        Step(115);
        Step(130);
        Assert.Equal(count, sent.Count);
        Assert.All(sent, s => Assert.Equal(f.A, s.To));           // never anyone else's
    }

    [Fact]
    public void A_rejoin_starts_a_new_session_token_and_a_game_that_cannot_take_a_view_gets_none_built()
    {
        var f = new TamingFixture().With(Def(new FeedStep(Bait, 1)));
        f.Begin();
        var tokens = new Queue<ulong>([11, 22]);
        var pub = new TamingViewPublisher { NewToken = () => tokens.Dequeue() };
        var sent = new List<TamingOwnerView>();
        pub.Step([(f.A, 5)], _ => throw new InvalidOperationException("built a view for a peer without kiln:taming"),
            1, 100, (o, b) => { sent.Add(TamingViewCodec.Read(b, out var err)!); return true; }, _ => false);
        Assert.Empty(sent);
        pub.Step([(f.A, 5)], f.Engine.ViewsOf, 1, 101, (o, b) => { sent.Add(TamingViewCodec.Read(b, out var err)!); return true; });
        pub.Step([(f.A, 9)], f.Engine.ViewsOf, 1, 103, (o, b) => { sent.Add(TamingViewCodec.Read(b, out var err)!); return true; });
        Assert.Equal([11ul, 22ul], sent.Select(v => v.CharacterSession));
        Assert.Equal([1ul, 1ul], sent.Select(v => v.Sequence));
    }

    [Fact]
    public void A_held_refund_shows_in_its_owner_s_view()
    {
        var f = new TamingFixture().With(Def(new FeedStep(Bait, 1), new FeedStep(Bait, 1)) with { Refund = TamingRefundPolicy.Escrow, HoldRefunds = TimeSpan.FromSeconds(60) });
        var p = f.Begin().Progress!;
        Assert.True(f.Advance(p, f.Stack(Bait)).Ok);
        f.World.Owners.Remove(f.A);
        f.Tick();
        var v = Assert.Single(f.Engine.ViewsOf(f.A));
        Assert.Equal((TamingState.Failed, 1, 0.0, Guid.Empty), (v.State, v.HeldRefunds, v.TimeLeft.TotalSeconds, v.StepChallenge));
    }
}

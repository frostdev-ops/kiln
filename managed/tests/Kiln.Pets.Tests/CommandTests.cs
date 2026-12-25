// SPDX-License-Identifier: MIT
// The owner's game orders its pets (PETS-2 item 4; 19d §4.8): kiln:pets v1 messages 2 (a command) and 3 (its answer)
// round-trip and refuse what is malformed before allocating; the server takes a command only as the sending peer's own
// player, rate-limited, asks the mods first, runs it as the same request a mod makes and answers that peer alone; the
// client completes a command's task with its answer, NoAnswer after 10 s, Disconnected on a disconnect; and a command
// reaches the roster and the broker (FakeWorld.Orders) through the facade.
using System.Buffers.Binary;
using System.Text;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.PetsTests;

public sealed class CommandTests : IDisposable
{
    private static readonly PetId PetA = new(new Guid("11111111-2222-3333-4444-555555555555"));

    public void Dispose()
    {
        PetsRuntime.StopForTests();
        PetsRuntime.TestRows = false;
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
    }

    // ---- the codec ----

    [Fact]
    public void A_command_round_trips_every_field_in_a_fixed_size()
    {
        var c = new PetCommand(PetCommandKind.CancelRevive, PetA)
        {
            RequestId = Guid.NewGuid(), ExpectedStateRevision = 0x0102030405060708, Target = new EntityId(4321), ReviveRequest = Guid.NewGuid(),
        };
        var bytes = PetCommandCodec.Write(c);
        Assert.Equal(PetCommandCodec.CommandBytes, bytes.Length);
        Assert.Equal(c, PetCommandCodec.Read(bytes, out var error));
        Assert.Null(error);
        foreach (var kind in Enum.GetValues<PetCommandKind>())
        {
            var k = new PetCommand(kind, PetA) { Target = new EntityId(9), ReviveRequest = Guid.NewGuid() };
            Assert.Equal(k, PetCommandCodec.Read(PetCommandCodec.Write(k), out _));
        }
    }

    [Fact]
    public void A_malformed_command_is_refused_with_why()
    {
        var good = PetCommandCodec.Write(new PetCommand(PetCommandKind.Stay, PetA));
        string? Why(byte[] b) { Assert.Null(PetCommandCodec.Read(b, out var e)); return e; }
        Assert.Equal("truncated", Why(good[..^1]));
        // (a single zero byte is the transport's padding, not a longer command: the next test)
        Assert.Equal("oversized", Why([.. good, 1]));
        Assert.Equal("oversized", Why([.. good, 0, 0, 0, 0]));
        var b1 = good.ToArray(); b1[0] = 9;
        Assert.Equal("protocol", Why(b1));
        var b2 = good.ToArray(); b2.AsSpan(1, 16).Clear();
        Assert.Equal("no operation id", Why(b2));
        var b3 = good.ToArray(); b3.AsSpan(17, 16).Clear();
        Assert.Equal("no pet", Why(b3));
        var b4 = good.ToArray(); b4[33] = 8;
        Assert.Equal("unknown command", Why(b4));
        Assert.Equal("an attack needs a target", Why(PetCommandCodec.Write(new PetCommand(PetCommandKind.Attack, PetA))));
        Assert.Equal("no revive operation", Why(PetCommandCodec.Write(new PetCommand(PetCommandKind.CancelRevive, PetA))));
    }

    [Fact]
    public void An_answer_round_trips_and_its_reason_is_cut_on_a_character()
    {
        var a = new PetCommandAnswer(false, "NotOwner: the pet is someone else's", Guid.NewGuid(), 42);
        Assert.Equal(a, PetCommandCodec.ReadAnswer(PetCommandCodec.WriteAnswer(a), out _));
        var ok = new PetCommandAnswer(true, null, Guid.NewGuid(), 7);
        Assert.Equal(ok, PetCommandCodec.ReadAnswer(PetCommandCodec.WriteAnswer(ok), out _));
        // 199 ASCII bytes then a 3-byte character: the cut drops the whole character, never half of it
        var longReason = new string('x', 199) + "€" + new string('y', 50);
        var back = PetCommandCodec.ReadAnswer(PetCommandCodec.WriteAnswer(a with { Reason = longReason }), out var error);
        Assert.Null(error);
        Assert.Equal(new string('x', 199), back!.Reason);
        Assert.True(Encoding.UTF8.GetByteCount(back.Reason!) <= PetCommandCodec.MaxReasonBytes);
        var bytes = PetCommandCodec.WriteAnswer(a);
        Assert.Null(PetCommandCodec.ReadAnswer(bytes[..^1], out var t));
        Assert.Equal("truncated", t);
        Assert.Null(PetCommandCodec.ReadAnswer([.. bytes, 1], out var tr));
        Assert.Equal("trailing bytes", tr);
        Assert.Null(PetCommandCodec.ReadAnswer([.. bytes, 0, 0, 0, 0], out var four));
        Assert.Equal("trailing bytes", four);
        var bad = bytes.ToArray(); bad[17] = 2;
        Assert.Null(PetCommandCodec.ReadAnswer(bad, out var r));
        Assert.Equal("value out of range", r);
        // (up to 3 bytes over the largest answer can be padding)
        Assert.Null(PetCommandCodec.ReadAnswer(new byte[PetCommandCodec.MaxAnswerBytes + 4], out var big));
        Assert.Equal("oversized", big);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void The_transport_s_padding_changes_neither_a_command_nor_its_answer(int zeros)
    {
        // kiln#448: the game's transport pads a one-frame message to a multiple of 4, so a joined player's 62-byte command
        // arrived as 64 bytes and was refused every time
        var command = new PetCommand(PetCommandKind.Attack, PetA) { Target = new EntityId(9) };
        Assert.Equal(command, PetCommandCodec.Read([.. PetCommandCodec.Write(command), .. new byte[zeros]], out var why));
        Assert.Null(why);
        foreach (var answer in new[] { new PetCommandAnswer(true, null, Guid.NewGuid(), 7),
                     new PetCommandAnswer(false, new string('x', PetCommandCodec.MaxReasonBytes), Guid.NewGuid(), 42) })  // the largest
        {
            Assert.Equal(answer, PetCommandCodec.ReadAnswer([.. PetCommandCodec.WriteAnswer(answer), .. new byte[zeros]], out why));
            Assert.Null(why);
        }
    }

    // ---- the server's side ----

    private sealed class Host
    {
        public readonly List<(PlayerRef Who, PetCommand Command)> Runs = [];
        public readonly List<PetCommandRequestedEvent> Asked = [];
        public readonly List<(uint Peer, PetCommandAnswer Answer)> Sent = [];
        public Func<PetCommand, PetResult> Result = c => new PetResult(true, null, new PetSnapshot { Id = c.Pet, StateRevision = 5 }, c.RequestId, []);
        public bool Veto;
        public readonly PetCommandHost H;

        public Host()
        {
            H = new PetCommandHost
            {
                PlayerOf = e => new PlayerRef(0, Guid.Empty, new EntityRef(e, 1)),
                PetOf = p => new PetSnapshot { Id = p },
                Ask = e =>
                {
                    Asked.Add(e);
                    if (Veto) { e.Cancel(); e.Reason = "not in the arena"; }
                    return e;
                },
                Run = (who, c) =>
                {
                    Runs.Add((who, c));
                    return Task.FromResult(Result(c));
                },
            };
        }

        public int Flush(Func<uint, bool>? alive = null) => H.Flush((peer, bytes) =>
        {
            if (alive is not null && !alive(peer)) return false;
            Sent.Add((peer, PetCommandCodec.ReadAnswer(bytes, out _)!));
            return true;
        });
    }

    [Fact]
    public void A_command_runs_as_the_sending_peers_own_player_and_is_answered_to_that_peer_alone()
    {
        var h = new Host();
        var c = new PetCommand(PetCommandKind.Stay, PetA) { ExpectedStateRevision = 4 };
        h.H.Receive(new PetCommandHost.Sender(0x81, new EntityId(3)), PetCommandCodec.Write(c), 0);
        var (who, ran) = Assert.Single(h.Runs);
        Assert.Equal(new EntityId(3), who.Entity.Id);
        Assert.Equal(c, ran);
        Assert.Equal(1, h.Flush());
        var (peer, answer) = Assert.Single(h.Sent);
        Assert.Equal(0x81u, peer);
        Assert.Equal(new PetCommandAnswer(true, null, c.RequestId, 5), answer);
        Assert.Equal(PetA, Assert.Single(h.Asked).Command.Pet);
        Assert.Equal(0, h.Flush());   // answered once
    }

    [Fact]
    public void A_peer_without_a_player_in_game_is_answered_NotInGame_and_nothing_runs()
    {
        var h = new Host();
        var c = new PetCommand(PetCommandKind.Summon, PetA);
        h.H.Receive(new PetCommandHost.Sender(0x82, EntityId.None), c, 0);
        Assert.Empty(h.Runs);
        Assert.Empty(h.Asked);
        h.Flush();
        Assert.False(Assert.Single(h.Sent).Answer.Ok);
        Assert.StartsWith("NotInGame", h.Sent[0].Answer.Reason);
    }

    [Fact]
    public void A_refused_request_is_answered_with_its_own_reason_and_revision()
    {
        var h = new Host { Result = c => new PetResult(false, "NotOwner: the pet is another character's", new PetSnapshot { Id = c.Pet, StateRevision = 9 }, c.RequestId, []) };
        var c = new PetCommand(PetCommandKind.Dismiss, PetA);
        h.H.Receive(new PetCommandHost.Sender(1, new EntityId(3)), c, 0);
        h.Flush();
        Assert.Equal(new PetCommandAnswer(false, "NotOwner: the pet is another character's", c.RequestId, 9), Assert.Single(h.Sent).Answer);
    }

    [Fact]
    public void A_mods_cancel_refuses_the_command_before_it_runs()
    {
        var h = new Host { Veto = true };
        var c = new PetCommand(PetCommandKind.Release, PetA);
        h.H.Receive(new PetCommandHost.Sender(1, new EntityId(3)), c, 0);
        Assert.Empty(h.Runs);
        h.Flush();
        var a = Assert.Single(h.Sent).Answer;
        Assert.False(a.Ok);
        Assert.Equal("RefusedByMod: not in the arena", a.Reason);
    }

    [Fact]
    public void Commands_are_rate_limited_per_peer_and_the_bucket_refills()
    {
        var h = new Host();
        var from = new PetCommandHost.Sender(7, new EntityId(3));
        for (var i = 0; i < 20; i++) h.H.Receive(from, new PetCommand(PetCommandKind.Follow, PetA), 0);
        Assert.Equal((int)PetCommandHost.Burst, h.Runs.Count);
        h.Flush();
        Assert.Equal(4, h.Sent.Count(s => s.Answer.Reason?.StartsWith("RateLimited", StringComparison.Ordinal) == true));
        // another peer has its own bucket
        h.H.Receive(new PetCommandHost.Sender(8, new EntityId(4)), new PetCommand(PetCommandKind.Follow, PetA), 0);
        Assert.Equal(17, h.Runs.Count);
        // half a second later: four more (8 a second)
        for (var i = 0; i < 6; i++) h.H.Receive(from, new PetCommand(PetCommandKind.Follow, PetA), 0.5);
        Assert.Equal(21, h.Runs.Count);
    }

    [Fact]
    public void An_answer_to_a_peer_that_left_is_dropped_and_a_request_that_throws_is_answered()
    {
        var h = new Host();
        h.H.Receive(new PetCommandHost.Sender(1, new EntityId(3)), new PetCommand(PetCommandKind.Stay, PetA), 0);
        Assert.Equal(0, h.Flush(alive: _ => false));
        Assert.Equal(0, h.H.Waiting);
        var off = new PetCommandHost
        {
            PlayerOf = e => new PlayerRef(0, Guid.Empty, new EntityRef(e, 1)),
            PetOf = _ => null,
            Ask = e => e,
            Run = (_, _) => throw new KilnUnavailableException("pets.follow", "needs pets.control"),
        };
        var c = new PetCommand(PetCommandKind.Follow, PetA);
        off.Receive(new PetCommandHost.Sender(2, new EntityId(3)), c, 0);
        PetCommandAnswer? got = null;
        off.Flush((_, b) => { got = PetCommandCodec.ReadAnswer(b, out var _e); return true; });
        Assert.NotNull(got);
        Assert.False(got!.Ok);
        Assert.StartsWith("Unavailable", got.Reason);
        Assert.Equal(c.RequestId, got.RequestId);
    }

    [Fact]
    public void A_command_reaches_the_roster_and_the_broker_through_the_facade()
    {
        // the facade's requests run on the tick thread: the kit's (its backend stays installed once a harness ran)
        using var kiln = new KilnHarness();
        kiln.Boot();
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
        PetCreatures.Source = new FakeCreatures();
        Pets.DefineAs(new PetDefinition { Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf" }, "mod-a");
        PetsRuntime.DrainEventsForTests(out _);
        var world = new FakeWorld();
        var store = new FakeStore();
        PetsRuntime.TestRows = true;
        var roster = PetsRuntime.UseForTests(world, store);
        roster.Post = _ => { };
        var a = new CharacterKey(0xA, Guid.NewGuid());
        var b = new CharacterKey(0xB, Guid.NewGuid());
        var ownerA = world.Join(a, new WorldPosition(10, 0, 10));
        var ownerB = world.Join(b, new WorldPosition(20, 0, 10));
        void Step(int n = 1) => kiln.Run(() =>
        {
            for (var i = 0; i < n; i++) { roster.Step(); world.Step++; world.Now += 1 / 60.0; }
        });
        var granted = kiln.Run(() => roster.Submit(new PetRoster.Op { Kind = PetRoster.Kind.Grant, OperationId = Guid.NewGuid(), OwnerKey = a, Definition = "mod-a:wolf", Payload = "g" }));
        Step(3);
        var pet = granted.Result.Pet!.Id;

        var sent = new List<(uint Peer, PetCommandAnswer Answer)>();
        var host = new PetCommandHost { PlayerOf = e => new PlayerRef(0, Guid.Empty, new EntityRef(e, 1)), Ask = e => e };
        int Flush() => host.Flush((peer, bytes) => { sent.Add((peer, PetCommandCodec.ReadAnswer(bytes, out _)!)); return true; });
        PetCommandAnswer Send(uint peer, EntityId player, PetCommand c)
        {
            sent.Clear();
            kiln.Run(() => host.Receive(new PetCommandHost.Sender(peer, player), PetCommandCodec.Write(c), world.Now));
            // a request's answer settles off the roster's step (its task continues asynchronously): step until it is there
            var until = DateTime.UtcNow.AddSeconds(10);
            while (sent.Count == 0 && DateTime.UtcNow < until)
            {
                Step();
                if (Flush() == 0) Thread.Sleep(2);
            }
            return Assert.Single(sent).Answer;
        }

        var summon = Send(1, ownerA.Entity.Id, new PetCommand(PetCommandKind.Summon, pet));
        Assert.True(summon.Ok, summon.Reason);
        Assert.Equal(PetPresence.Live, roster.Get(pet)!.Presence);
        var stay = Send(1, ownerA.Entity.Id, new PetCommand(PetCommandKind.Stay, pet));
        Assert.True(stay.Ok, stay.Reason);
        Assert.Equal(PetOrder.Stay, roster.Get(pet)!.RequestedOrder);
        Assert.Equal((roster.Get(pet)!.Body.Id.Value, PetOrder.Stay), world.Orders[^1]);
        Assert.Equal(roster.Get(pet)!.StateRevision, stay.StateRevision);
        // another player's game cannot order it
        var theirs = Send(2, ownerB.Entity.Id, new PetCommand(PetCommandKind.Follow, pet));
        Assert.False(theirs.Ok);
        Assert.StartsWith("NotOwner", theirs.Reason);
        Assert.Equal(PetOrder.Stay, roster.Get(pet)!.RequestedOrder);
        // a resend of the same operation gives the first answer again, and changes nothing
        var follow = new PetCommand(PetCommandKind.Follow, pet);
        var first = Send(1, ownerA.Entity.Id, follow);
        var orders = world.Orders.Count;
        var again = Send(1, ownerA.Entity.Id, follow);
        Assert.Equal(first, again);
        Assert.Equal(orders, world.Orders.Count);
    }

    // ---- the client's side ----

    private sealed class Delays
    {
        public readonly List<TaskCompletionSource> Pending = [];
        public Task Delay(double seconds)
        {
            var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Pending.Add(t);
            return t.Task;
        }
    }

    [Fact]
    public void A_client_command_completes_with_its_answer_and_an_unknown_answer_is_ignored()
    {
        var c = new PetCommandClient();
        var wire = new List<byte[]>();
        var d = new Delays();
        var cmd = new PetCommand(PetCommandKind.Summon, PetA);
        var t = c.Send(cmd, b => { wire.Add(b); return true; }, d.Delay);
        Assert.Equal(cmd, PetCommandCodec.Read(Assert.Single(wire), out _));
        Assert.False(t.IsCompleted);
        Assert.False(c.Answer(new PetCommandAnswer(true, null, Guid.NewGuid(), 1)));
        // the same operation id while it is pending: the same task, sent once
        Assert.Same(t, c.Send(cmd, b => { wire.Add(b); return true; }, d.Delay));
        Assert.Single(wire);
        Assert.True(c.Answer(new PetCommandAnswer(true, null, cmd.RequestId, 3)));
        Assert.True(t.Wait(1000));
        Assert.Equal(new PetCommandAnswer(true, null, cmd.RequestId, 3), t.Result);
        Assert.Equal(0, c.Pending);
    }

    [Fact]
    public void Resending_a_completed_command_gets_its_own_timeout()
    {
        var client = new PetCommandClient();
        var command = new PetCommand(PetCommandKind.Stay, PetA);
        var answer = new PetCommandAnswer(true, null, command.RequestId, 3);
        var firstTimer = new TaskCompletionSource();
        var retryTimer = new TaskCompletionSource();

        var first = client.Send(command, _ => true, _ => firstTimer.Task);
        Assert.True(client.Answer(answer));
        Assert.Equal(answer, first.GetAwaiter().GetResult());
        var retry = client.Send(command, _ => true, _ => retryTimer.Task);
        firstTimer.SetResult();
        Assert.False(retry.IsCompleted);
        Assert.True(client.Answer(answer));
        Assert.Equal(answer, retry.GetAwaiter().GetResult());
        retryTimer.SetResult();
    }

    [Fact]
    public void No_answer_in_time_is_NoAnswer_a_disconnect_ends_every_command_and_an_unsent_one_is_NotSent()
    {
        var c = new PetCommandClient();
        var d = new Delays();
        var late = c.Send(new PetCommand(PetCommandKind.Stay, PetA), _ => true, d.Delay);
        d.Pending[0].SetResult();
        Assert.True(late.Wait(1000));
        Assert.Equal("NoAnswer", late.Result.Reason?.Split(':')[0]);
        var x = c.Send(new PetCommand(PetCommandKind.Stay, PetA), _ => true, d.Delay);
        var y = c.Send(new PetCommand(PetCommandKind.Follow, PetA), _ => true, d.Delay);
        c.Disconnected();
        Assert.True(Task.WaitAll([x, y], 1000));
        Assert.All(new[] { x.Result, y.Result }, a => Assert.StartsWith("Disconnected", a.Reason));
        Assert.Equal(0, c.Pending);
        var unsent = c.Send(new PetCommand(PetCommandKind.Stay, PetA), _ => false, d.Delay);
        Assert.True(unsent.IsCompleted);
        Assert.StartsWith("NotSent", unsent.Result.Reason);
        // an answer that comes after the timeout is not taken twice
        Assert.False(c.Answer(new PetCommandAnswer(true, null, late.Result.RequestId, 1)));
    }
}

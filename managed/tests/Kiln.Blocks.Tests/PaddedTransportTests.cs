// SPDX-License-Identifier: MIT
// kiln#448: the game's transport pads every frame with zeros to a multiple of 4 bytes, and the engine cuts that only from a
// fragmented message. The lab transport and the tests' loopbacks did not pad, so no test saw Kiln's own readers refuse a
// real game's messages: a pet command (62 bytes) arrived as 64 and was refused every time, in a hosted world too. Here
// those messages go through the real engine over a loopback that pads like the game, each read by its own codec
// (kiln:commands does so in Kiln.Api.Tests' CommandIndexLoopbackTests).
using Xunit;

namespace Kiln.BlockTests;

public sealed class PaddedTransportTests : IDisposable
{
    private const uint Player = 0x81;  // a dedicated server's player

    /// <summary>One engine in both roles; every frame is padded as native/services/net/session_io.cpp's send_message does.</summary>
    private sealed class PaddedLoop : INetTransport
    {
        public readonly Queue<(uint From, byte[] Frame)> Inbox = new();

        public int Send(uint to, byte[] frame)
        {
            var wire = new byte[(frame.Length + 3) & ~3];
            frame.CopyTo(wire, 0);
            Inbox.Enqueue((to == NetNative.PeerServer ? Player : NetNative.PeerServer, wire));
            return NetNative.Ok;
        }

        public NetNative.Status Status() => new() { Roles = NetNative.RoleServer | NetNative.RoleClient, MaxFrame = 8000 };
        public NetNative.PeerInfo? Info(uint p) => new NetNative.PeerInfo { Peer = p, Flags = p == Player ? NetNative.PeerProved : 0 };
        public int Kick(uint p, uint reason) => NetNative.Ok;

        public void Pump()
        {
            for (var i = 0; i < 64 && Inbox.Count > 0; i++)
                while (Inbox.TryDequeue(out var f)) NetEngine.OnFrame(f.From, f.Frame);
        }
    }

    private sealed class OpenGate : NetAdmission.IGate
    {
        public int Set(uint mode) => NetNative.Ok;
        public int Release(uint peer) => NetNative.Ok;
        public NetNative.GateInfo Read() => new() { Caps = NetNative.GateCanHold | NetAdmission.GateCanHoldAll, Mode = uint.MaxValue };
        public int Kick(uint peer, uint reason) => NetNative.Ok;
    }

    private readonly PaddedLoop _loop = new();
    private readonly bool _modsLoaded = Lifecycle.ModsLoaded;
    private NetChannel? _channel;

    public PaddedTransportTests()
    {
        NetNative.TestTransport = _loop;
        NetEngine.TestServerRole = true;
        NetEngine.TestHosting = false;
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = new OpenGate();
        Lifecycle.ModsLoaded = true;
    }

    public void Dispose()
    {
        _channel?.Dispose();
        NetEngine.OnPeer(NetNative.PeerServer, false);
        NetEngine.OnPeer(Player, false);
        NetEngine.TestHosting = null;
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = null;
        NetEngine.UseConfigForTests(new NetworkConfig());
        NetNative.TestTransport = null;
        NetEngine.TestServerRole = null;
        Lifecycle.ModsLoaded = _modsLoaded;
    }

    private NetPeer Join()
    {
        NetEngine.OnPeer(Player, true);
        var p = NetEngine.ServerPeers().Single(x => x.Id == Player);
        NetEngine.RefreshInfo(p);
        NetEngine.OnPeer(NetNative.PeerServer, true);
        NetEngine.ServerLink!.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
        for (var frame = 0; frame < 3; frame++)
        {
            NetEngine.ClientUiFrame();
            _loop.Pump();
        }
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerLink!.State);
        return p;
    }

    private static StatusAuras.Entry[] Statuses(byte[] body)
    {
        var r = new NetReader(body);
        return StatusAuras.Decode(ref r).Entries;
    }

    [Fact]
    public void Every_padded_message_reads_as_it_was_sent()
    {
        var command = new PetCommand(PetCommandKind.Attack, new PetId(Guid.NewGuid())) { Target = new EntityId(9) };
        var answer = new PetCommandAnswer(false, "NotOwner: the pet is someone else's", command.RequestId, 42);
        var pets = new PetOwnerView(1, 77, 5, [new PetViewEntry { Id = command.Pet, Definition = "mod-a:wolf", Label = "Rex",
            Body = new PetBodyViewKey(3001, 7), StateRevision = 9, DurableRevision = 8, OrderState = PetOrderState.CarriedOut }]);
        var taming = new TamingOwnerView(7, 0x1234, 9, [new TamingAttemptView { Attempt = new TameAttemptId(Guid.NewGuid()),
            Definition = "mod-a:wolf", State = TamingState.Active, CompletedSteps = 1, TotalSteps = 3, NextStep = "feed", Revision = 4,
            StepChallenge = Guid.NewGuid(), TimeLeft = TimeSpan.FromSeconds(12.5), Target = 500 }]);
        // as many statuses as one snapshot holds: exactly the channel's limit, so the padding is over it
        var statuses = Enumerable.Range(1, StatusAuras.MaxVisible).Select(i =>
            new StatusAuras.Entry(new StatusAuras.Key(new EntityId((uint)i), Guid.NewGuid(), i), new WorldPosition(i, 2, 3))).ToArray();
        var snapshot = new NetWriter();
        StatusAuras.Encode(new(statuses), snapshot);

        var got = new Dictionary<ushort, byte[]>();
        _channel = NetEngine.Open("test:padded", "1", required: false, maxMessageBytes: snapshot.Length)
            .OnRaw((_, id, body) => got[id] = body.ToArray());
        var player = Join();
        var sentCommand = PetCommandCodec.Write(command);
        Assert.True(_channel.SendRaw(NetEngine.ServerLink!, PetCommandCodec.CommandMessage, sentCommand));
        Assert.True(_channel.SendRaw(player, PetCommandCodec.AnswerMessage, PetCommandCodec.WriteAnswer(answer)));
        Assert.True(_channel.SendRaw(player, PetViewCodec.OrdersMessage, PetViewCodec.WriteOrders(pets)));
        Assert.True(_channel.SendRaw(player, PetViewCodec.ViewMessage, PetViewCodec.Write(pets)));
        Assert.True(_channel.SendRaw(player, 100, TamingViewCodec.Write(taming, TamingViewCodec.Protocol2)));
        Assert.True(_channel.SendRaw(player, 101, snapshot.ToArray()));
        _loop.Pump();
        Assert.Equal(6, got.Count);

        Assert.Equal((62, 64), (sentCommand.Length, got[PetCommandCodec.CommandMessage].Length));  // the loopback does pad
        Assert.Equal(command, PetCommandCodec.Read(got[PetCommandCodec.CommandMessage], out var why));
        Assert.Null(why);
        Assert.Equal(answer, PetCommandCodec.ReadAnswer(got[PetCommandCodec.AnswerMessage], out why));
        var orders = PetViewCodec.ReadOrders(got[PetViewCodec.OrdersMessage], out why);
        Assert.Null(why);
        Assert.Equal(PetOrderState.CarriedOut, Assert.Single(orders!.Into(pets).Entries).OrderState);
        Assert.Equal(PetViewCodec.Write(pets), PetViewCodec.Write(PetViewCodec.Read(got[PetViewCodec.ViewMessage], out why)!));
        Assert.Equal(TamingViewCodec.Write(taming, TamingViewCodec.Protocol2),
            TamingViewCodec.Write(TamingViewCodec.Read(got[100], out why)!, TamingViewCodec.Protocol2));
        Assert.Equal(snapshot.Length, got[101].Length);  // cut back to the channel's limit
        Assert.Equal(statuses, Statuses(got[101]));
    }
}

// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Reflection;
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>EMBER #5 (JaceTheGrayOne, dev.30.4): in a world the player hosts, <c>Network.Channel(name, "1", required: false)</c>
/// then <c>SendToServer</c> gave false for 16 to 20 s after entering the world; joined to a dedicated server the first answer
/// came in under 100 ms. In a hosted world the server is the same process, with the same channels and ids, but a channel
/// opened after the WELCOME reached it only once the server's channel table came back over the game's own connection (whose
/// receive loop freed such frames before 0.2.0-dev.32's net-join-drain). Now the hosting game's link has every channel open
/// here at once, both ways, and <see cref="NetChannel.Ready"/> says when a channel starts to reach a peer.
/// <para>One engine plays both roles over a loopback (as HeldHelloTests).</para></summary>
[Collection(nameof(SteamGuardRelayTests))]  // the engine's statics: never at once with the other engine tests
public sealed partial class ChannelReadyTests : IDisposable
{
    private readonly AdmissionTests.FakeGate _gate = new();
    private readonly Loop _loop;
    private readonly bool _modsLoaded = Lifecycle.ModsLoaded;
    private readonly IKilnBackend _previousBackend = Backend.Current;
    private readonly List<NetChannel> _opened = [];
    private readonly TickBackend _backend = new();

    /// <summary>The loopback; <see cref="Peer"/> is the client's machine as the server sees it: 0x80 is the hosting player's own
    /// game (machine slot 0), 0x81 a player on a dedicated server.</summary>
    private sealed class Loop : INetTransport
    {
        public uint Peer = 0x80;
        public readonly ConcurrentQueue<(uint From, byte[] Frame)> Inbox = new();
        public readonly ConcurrentQueue<(uint To, byte[] Frame)> Sent = new();
        public bool Pad;  // zeros to a multiple of 4, as the game's transport (native/services/net/session_io.cpp)

        public int Send(uint to, byte[] frame)
        {
            if (Pad) Array.Resize(ref frame, (frame.Length + 3) & ~3);
            Sent.Enqueue((to, frame));
            if (to == NetNative.PeerServer) Inbox.Enqueue((Peer, frame));
            else if (to == Peer) Inbox.Enqueue((NetNative.PeerServer, frame));
            return NetNative.Ok;
        }

        public NetNative.Status Status() => new() { Roles = NetNative.RoleServer | NetNative.RoleClient, MaxFrame = 1200 };
        public NetNative.PeerInfo? Info(uint p) => new NetNative.PeerInfo { Peer = p, Flags = p == Peer ? NetNative.PeerProved : 0 };
        public int Kick(uint p, uint reason) => NetNative.Ok;

        public void Pump()
        {
            for (var i = 0; i < 16 && !Inbox.IsEmpty; i++)
                while (Inbox.TryDequeue(out var f)) NetEngine.OnFrame(f.From, f.Frame);
        }
    }

    private sealed class TickBackend : IKilnBackend
    {
        public bool OnTick = true;  // false: the calls come from another thread (a hosted world's main thread)
        public string Version => "0.2.0-dev.32";
        public bool IsTickThread => OnTick;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    public sealed record Note(int N) : INetMessage<Note>
    {
        public void Encode(NetWriter w) => w.Int32(N);
        public static Note Decode(ref NetReader r) => new(r.Int32());
    }

    /// <summary>The hosting player's game (0x80) by default; <see cref="Hosting"/> makes it a dedicated server's player.</summary>
    public ChannelReadyTests()
    {
        _loop = new Loop();
        Backend.Current = _backend;
        NetNative.TestTransport = _loop;
        NetEngine.TestServerRole = true;
        typeof(NetEngine).GetField("TestHosting", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, (bool?)true);
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = _gate;
        Lifecycle.ModsLoaded = true;
    }

    public void Dispose()
    {
        foreach (var c in _opened) c.Dispose();
        NetEngine.OnPeer(NetNative.PeerServer, false);
        NetEngine.OnPeer(_loop.Peer, false);
        typeof(NetEngine).GetField("TestHosting", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, null);
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = null;
        NetEngine.UseConfigForTests(new NetworkConfig());
        NetNative.TestTransport = null;
        NetEngine.TestServerRole = null;
        Lifecycle.ModsLoaded = _modsLoaded;
        Backend.Current = _previousBackend;
    }

    private void Hosting(bool on, uint peer)
    {
        typeof(NetEngine).GetField("TestHosting", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, (bool?)on);
        _loop.Peer = peer;
    }

    private NetChannel Open(string name, List<int>? got = null)
    {
        var ch = NetEngine.Open(name, "1", required: false, maxMessageBytes: 0)  // Network.Channel
            .Register<Note>((m, ctx) => got?.Add(m.N), NetDirection.Both);
        _opened.Add(ch);
        return ch;
    }

    private NetPeer Join()
    {
        NetEngine.OnPeer(_loop.Peer, true);
        var p = NetEngine.ServerPeers().Single(x => x.Id == _loop.Peer);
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

    private static void ServerTick() =>
        typeof(NetEngine).GetMethod("ServerTick", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [new TickInfo()]);

    private static void ClientTimers() =>
        typeof(NetEngine).GetMethod("ClientTimers", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);

    [Fact]
    public void A_channel_opened_after_the_welcome_reaches_the_hosted_worlds_own_server_at_once()
    {
        var server = new List<int>();
        var p = Join();
        var ch = Open("ember:late", server);  // a feature that opens its channel once the player is in the world
        Assert.True(ch.SendToServer(new Note(7)), "a hosting game's channel did not reach its own server");
        Assert.True(ch.SendTo(p, new Note(8)), "the hosted server did not reach its host's game on the new channel");
        _loop.Pump();
        Assert.Contains(7, server);  // the server side got it (its HELLO update went first)
        Assert.Contains(8, server);  // and the host's game got the server's
    }

    [Fact]
    public void On_a_dedicated_server_a_channel_opened_later_reaches_it_when_the_server_has_it_and_says_so()
    {
        Hosting(false, 0x81);
        var p = Join();
        var ch = Open("ember:dedicated");
        // this process is both roles here, so the server has it too; until its table says so the client may not use its id
        Assert.False(ch.SendToServer(new Note(1)));
        _loop.Pump();          // the client's HELLO update, the server's WELCOME with the table
        Assert.True(ch.SendToServer(new Note(2)));
        Assert.True(p.HasChannel("ember:dedicated"));
    }
}

// SPDX-License-Identifier: MIT
// HiddenLines (kiln.chat's hidden lines, C#) on a fake table, and NetChannel.UseHiddenLines over it: what a handler gets,
// what a send hands the service, the server's setting, and that nothing a player sends passes for the server's. The
// service's own behaviour (the wire form, the limits, the game side) is tested in native/services/chat/tests.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.Api.Tests;

public sealed unsafe class HiddenLinesTests : KilnTest
{
    private readonly List<NetChannel> _channels = [];
    private FakeHidden? _fake;

    public override void Dispose()
    {
        foreach (var c in _channels) c.Dispose();
        NetEngine.OnPeer(NetNative.PeerServer, false);
        NetHiddenFallback.ResetForTests();
        ChatConfig.ResetForTests();
        _fake?.Dispose();
        Chat.ResetTableForTests();
        base.Dispose();
    }

    private FakeHidden Fake() => _fake = new FakeHidden(Backend.Tables);

    // ---- the wrapper ----

    [Fact]
    public void Without_hidden_lines_in_the_service_status_says_so_and_nothing_is_sent()
    {
        Chat.ResetTableForTests();
        var status = HiddenLines.Status;
        Assert.Equal((HiddenLinesState.Unsupported, HiddenLinesState.Unsupported), (status.Client, status.Server));
        Assert.NotEqual("", status.ClientReason);
        Assert.False(HiddenLines.Send("mymod", "x"));
        Assert.False(HiddenLines.Broadcast("mymod", "x"));
        Assert.Throws<KilnUnavailableException>(() => HiddenLines.On("mymod", _ => { }));
        Assert.Throws<KilnUnavailableException>(() => HiddenLines.OnServer("mymod", _ => { }));
    }

    [Fact]
    public void A_send_hands_the_service_the_mods_owner_the_channel_and_the_bytes()
    {
        var fake = Fake();
        var mod = NewMod("sender");
        Assert.True(As(mod, () => HiddenLines.Send("mymod", "héllo")));
        var sent = Assert.Single(fake.Sent);
        Assert.Equal((mod.Owner, "mymod"), (sent.Owner, sent.Channel));
        Assert.Equal(Encoding.UTF8.GetBytes("héllo"), sent.Data);

        Assert.True(HiddenLines.SendTo(new EntityId(12), "mymod", new byte[] { 0, 1, 255 }));
        Assert.Equal((12u, "mymod"), (fake.SentTo[^1].To, fake.SentTo[^1].Channel));
        Assert.Equal(new byte[] { 0, 1, 255 }, fake.SentTo[^1].Data);
        Assert.False(HiddenLines.SendTo(EntityId.None, "mymod", "x"));  // no player: never "everyone"
        Assert.Single(fake.SentTo);
        Assert.True(HiddenLines.Broadcast("mymod", ""));
        Assert.Equal(0u, fake.SentTo[^1].To);
    }

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("tab\there")]
    [InlineData("é")]
    [InlineData("123456789012345678901234567890123")]  // 33
    public void A_bad_channel_is_the_callers_mistake(string channel)
    {
        var fake = Fake();
        Assert.Throws<ArgumentException>(() => HiddenLines.Send(channel, "x"));
        Assert.Throws<ArgumentException>(() => HiddenLines.On(channel, _ => { }));
        Assert.Empty(fake.Sent);
        Assert.Empty(fake.Subs);
    }

    [Fact]
    public void Too_long_throws_and_a_refusal_answers_false()
    {
        var fake = Fake();
        Assert.True(HiddenLines.Send("mymod", new byte[HiddenLines.MaxBytes]));
        Assert.Throws<ArgumentException>(() => HiddenLines.Send("mymod", new byte[HiddenLines.MaxBytes + 1]));
        foreach (var rc in new[] { 2, 3, 5, 6 })
        {
            fake.Result = rc;
            Assert.False(HiddenLines.Send("mymod", "x"));
            Assert.False(HiddenLines.SendTo(new EntityId(12), "mymod", "x"));
        }
        fake.Result = 7;
        Assert.Throws<InvalidOperationException>(() => HiddenLines.Send("mymod", "x"));
    }

    [Fact]
    public void A_listener_gets_what_arrives_until_it_is_disposed()
    {
        var fake = Fake();
        var got = new List<HiddenLine>();
        var listening = As(NewMod("listener"), () => HiddenLines.OnServer("mymod", line => got.Add(line), keep: true));
        var sub = Assert.Single(fake.Subs);
        Assert.Equal((0u, 1u, "mymod"), (sub.Side, sub.Flags, sub.Channel));

        fake.Arrive(side: 0, from: 0, entity: 12, "mymod", "hi"u8.ToArray());
        var line = Assert.Single(got);
        Assert.Equal(("mymod", "hi", HiddenLineOrigin.Player, true), (line.Channel, line.Text, line.Origin, line.OnServer));
        Assert.Equal((new EntityId(12), "Guest", 0x81u, 777UL), (line.Sender, line.SenderName, line.Connection, line.AccountId));

        listening.Dispose();
        listening.Dispose();
        Assert.Empty(fake.Subs);
    }

    [Fact]
    public void A_handler_that_keeps_throwing_is_removed_and_the_others_still_hear()
    {
        var fake = Fake();
        int bad = 0, good = 0;
        As(NewMod("thrower"), () => HiddenLines.On("mymod", _ => { bad++; throw new InvalidOperationException("boom"); }));
        As(NewMod("hearer"), () => HiddenLines.On("mymod", _ => good++));
        for (var i = 0; i < 8; i++) fake.Arrive(side: 1, from: 0, entity: 0, "mymod", [1]);
        Assert.Equal((5, 8), (bad, good));
        Assert.Single(fake.Subs);
    }

    [Fact]
    public void A_listener_removed_while_it_is_still_being_added_leaves_nothing_behind()
    {
        var fake = Fake();
        var heard = 0;
        fake.Subscribed = () =>
        {
            for (var i = 0; i < 5; i++) fake.Arrive(side: 0, from: 0, entity: 0, "mymod", [1]);
        };
        // with keep, a subscription nobody hears any more would go on holding the lines back
        HiddenLines.OnServer("mymod", _ => { heard++; throw new InvalidOperationException("boom"); }, keep: true);
        Assert.Equal(5, heard);
        Assert.Empty(fake.Subs);
    }

    [Fact]
    public void A_mods_listeners_go_when_it_unloads()
    {
        var fake = Fake();
        var mod = NewMod("leaver");
        As(mod, () => HiddenLines.On("mymod", _ => { }));
        As(mod, () => HiddenLines.OnServer("other", _ => { }));
        As(NewMod("stayer"), () => HiddenLines.On("mymod", _ => { }));
        Assert.Equal(3, fake.Subs.Count);
        mod.Retire();
        Assert.Single(fake.Subs);
    }

    // ---- the server's setting ----

    [Theory]
    [InlineData("""{"hiddenLines": false}""", false, false)]
    [InlineData("""{"hiddenLines": true}""", true, false)]
    [InlineData("""{"rich": false}""", null, false)]
    [InlineData("""{"hiddenLines": "no"}""", null, true)]
    [InlineData("""[1]""", null, false)]
    public void Chat_json_hiddenLines(string json, bool? expected, bool complains)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(expected, ChatConfig.ParseHidden(doc.RootElement, out var error));
        Assert.Equal(complains, error is not null);
    }

    [Fact]
    public void A_server_that_switches_them_off_tells_the_service_and_joining_games()
    {
        var fake = Fake();
        File.WriteAllText(Path.Combine(KilnPaths.Config, "chat.json"), """{"hiddenLines": false}""");
        ChatConfig.ResetForTests();
        HiddenLines.ApplySetting();
        HiddenLines.ApplySetting();
        Assert.Equal((0u, 1u), Assert.Single(fake.Refused));
        Assert.Equal("off", NetEngine.PropertyOf(HiddenLines.HandshakeKey)!.Value.Provider());
    }

    [Fact]
    public void What_the_joined_server_says_is_followed()
    {
        var fake = Fake();
        HiddenLines.Follow(new Dictionary<string, string> { [HiddenLines.HandshakeKey] = "off" });
        HiddenLines.Follow(new Dictionary<string, string> { [HiddenLines.HandshakeKey] = "" });
        HiddenLines.Follow(new Dictionary<string, string>());  // a 33.x server says nothing
        HiddenLines.Follow(null);
        Assert.Equal(new[] { (1u, 1u), (1u, 0u), (1u, 0u), (1u, 0u) }, fake.Refused.Select(r => (r.Side, r.Refused)));
    }

    // ---- Kiln.Network over hidden lines ----

    private sealed record Ping(uint N);

    private sealed class Carrier : NetHiddenFallback.ICarrier
    {
        public bool Listening;
        public readonly List<byte[]> Sent = [];
        public void Listen() => Listening = true;

        public bool Send(byte[] message)
        {
            Sent.Add(message);
            return true;
        }
    }

    private NetChannel Channel(string name, List<(uint N, NetContext Context)> got, NetDirection direction = NetDirection.Both)
    {
        var channel = Network.Channel(name, "1", required: false);
        _channels.Add(channel);
        channel.Register<Ping>(1, static (m, w) => w.UInt32(m.N), static (ref NetReader r) => new Ping(r.UInt32()),
            (m, c) => got.Add((m.N, c)), direction);
        return channel;
    }

    private static NetPeer Server(NetPeerState state)
    {
        NetEngine.OnPeer(NetNative.PeerServer, true);
        var server = NetEngine.ServerLink!;
        server.State = state;
        return server;
    }

    [Fact]
    public void A_channel_that_asked_reaches_the_other_players_when_the_server_has_no_Kiln()
    {
        var carrier = new Carrier();
        NetHiddenFallback.Carrier = carrier;
        var got = new List<(uint N, NetContext Context)>();
        var channel = Channel("test:hidden-vanilla", got).UseHiddenLines();
        Assert.True(channel.UsesHiddenLines);
        Assert.True(carrier.Listening);

        var server = Server(NetPeerState.Connecting);
        Assert.False(channel.SendToServer(new Ping(1)));  // the handshake runs: not known yet
        server.State = NetPeerState.Vanilla;
        Assert.True(channel.SendsOverHiddenLines);
        Assert.True(channel.SendToServer(new Ping(7)));
        var message = Assert.Single(carrier.Sent);

        NetHiddenFallback.Receive(message, new EntityId(12));  // as another player's game gets it
        var (n, context) = Assert.Single(got);
        Assert.Equal((7u, true, new EntityId(12), NetDirection.ToClient),
            (n, context.OverHiddenLines, context.Player, context.Direction));
    }

    [Fact]
    public void Nothing_a_player_sends_passes_for_a_server_that_has_the_channel()
    {
        NetHiddenFallback.Carrier = new Carrier();
        var got = new List<(uint N, NetContext Context)>();
        var channel = Channel("test:hidden-served", got).UseHiddenLines();
        var message = NetHiddenFallback.Encode("test:hidden-served", "1", 1, [9, 0, 0, 0])!;

        var server = Server(NetPeerState.Ready);
        server.Channels = new(StringComparer.Ordinal) { ["test:hidden-served"] = 1 };
        Assert.False(channel.SendsOverHiddenLines);
        NetHiddenFallback.Receive(message, new EntityId(12));
        Assert.Empty(got);

        server.Channels = new(StringComparer.Ordinal);  // a Kiln server without the mod
        Assert.True(channel.SendsOverHiddenLines);
        NetHiddenFallback.Receive(message, new EntityId(12));
        Assert.Equal(9u, Assert.Single(got).N);
    }

    [Fact]
    public void Without_asking_nothing_listens_leaves_or_arrives()
    {
        var carrier = new Carrier();
        NetHiddenFallback.Carrier = carrier;
        var got = new List<(uint N, NetContext Context)>();
        var channel = Channel("test:hidden-not-asked", got);
        Server(NetPeerState.Vanilla);
        Assert.False(carrier.Listening);
        Assert.False(channel.SendsOverHiddenLines);
        Assert.False(channel.SendToServer(new Ping(1)));
        NetHiddenFallback.Receive(NetHiddenFallback.Encode("test:hidden-not-asked", "1", 1, [1, 0, 0, 0])!, default);
        Assert.Empty(carrier.Sent);
        Assert.Empty(got);
    }

    [Fact]
    public void Only_handlers_for_a_client_run_and_only_for_the_same_version()
    {
        NetHiddenFallback.Carrier = new Carrier();
        var got = new List<(uint N, NetContext Context)>();
        Channel("test:hidden-toserver", got, NetDirection.ToServer).UseHiddenLines();
        Server(NetPeerState.Vanilla);
        NetHiddenFallback.Receive(NetHiddenFallback.Encode("test:hidden-toserver", "1", 1, [1, 0, 0, 0])!, default);
        NetHiddenFallback.Receive(NetHiddenFallback.Encode("test:hidden-toserver", "2", 1, [1, 0, 0, 0])!, default);
        NetHiddenFallback.Receive(NetHiddenFallback.Encode("test:hidden-nobody", "1", 1, [1, 0, 0, 0])!, default);
        Assert.Empty(got);
    }

    [Fact]
    public void A_message_that_does_not_fit_or_is_cut_short_is_refused()
    {
        Assert.Null(NetHiddenFallback.Encode("c", "1", 1, new byte[NetHiddenFallback.MaxBytes]));
        var whole = NetHiddenFallback.Encode("test:x", "1.0", 0x1234, [5])!;
        Assert.True(NetHiddenFallback.TryDecode(whole, out var name, out var version, out var id, out var body));
        Assert.Equal(("test:x", "1.0", (ushort)0x1234, whole.Length - 1), (name, version, id, body));
        for (var length = 0; length < body; length++)
            Assert.False(NetHiddenFallback.TryDecode(whole.AsSpan(0, length), out _, out _, out _, out _), $"{length}");
        whole[0] = 2;
        Assert.False(NetHiddenFallback.TryDecode(whole, out _, out _, out _, out _));
    }

    // Kiln.Chat's carrier between the two: a channel's message as a hidden line and back, another player's only.
    [Fact]
    public void Kiln_Chat_carries_a_channels_message()
    {
        var fake = Fake();
        NetHiddenFallback.Carrier = new HiddenLines.NetworkCarrier();
        var got = new List<(uint N, NetContext Context)>();
        var asker = NewMod("pinger");
        var channel = As(asker, () => Channel("test:hidden-carried", got).UseHiddenLines());
        var sub = Assert.Single(fake.Subs);
        Assert.Equal((1u, "kiln.net"), (sub.Side, sub.Channel));
        Assert.Equal(0ul, Assert.Single(fake.SubOwners));  // Kiln's own listener, not the asking mod's

        Server(NetPeerState.Vanilla);
        Assert.True(channel.SendToServer(new Ping(3)));
        var sent = Assert.Single(fake.Sent);
        Assert.Equal("kiln.net", sent.Channel);

        fake.Arrive(side: 1, from: 1 /* this game's echo */, entity: 0, "kiln.net", sent.Data);
        Assert.Empty(got);
        fake.Arrive(side: 1, from: 0, entity: 12, "kiln.net", sent.Data);
        Assert.Equal(3u, Assert.Single(got).N);
        Assert.Single(fake.Subs);  // one listener, whoever asked
        asker.Retire();
        Assert.Single(fake.Subs);  // and it stays when the asking mod unloads
    }

    // ---- the fake ----

    private sealed class FakeHidden : IDisposable
    {
        private static FakeHidden? _current;
        private readonly Chat.TableHidden* _table;
        private readonly FakeServiceRegistration _registration;
        private ulong _next;

        public readonly List<(ulong Owner, string Channel, byte[] Data)> Sent = [];
        public readonly List<(uint To, string Channel, byte[] Data)> SentTo = [];
        public readonly List<(ulong Handle, uint Side, uint Flags, string Channel, nint Fn, nint User)> Subs = [];
        public readonly List<(uint Side, uint Refused)> Refused = [];
        public readonly List<ulong> SubOwners = [];
        public Action? Subscribed;  // runs inside the service's subscribe, before it answers
        public int Result;

        public FakeHidden(Dictionary<string, nint> tables)
        {
            _current = this;
            _table = (Chat.TableHidden*)NativeMemory.AllocZeroed((nuint)sizeof(Chat.TableHidden));
            _table->Base.Base.Base.Header = new ServiceHeader { Size = (uint)sizeof(Chat.TableHidden), Version = 1 };
            _table->Base.Base.Base.FindPlayer = &FindPlayer;
            _table->HiddenSend = &Send;
            _table->HiddenSendTo = &SendTo;
            _table->HiddenSubscribe = &Subscribe;
            _table->HiddenUnsubscribe = &Unsubscribe;
            _table->HiddenStatus = &Status;
            _table->HiddenRefuse = &Refuse;
            Chat.ResetTableForTests();
            _registration = new FakeServiceRegistration(tables, "kiln.chat", (nint)_table);
        }

        public void Dispose()
        {
            _registration.Dispose();
            if (ReferenceEquals(_current, this)) _current = null;
            NativeMemory.Free(_table);
        }

        public void Arrive(uint side, uint from, uint entity, string channel, byte[] data)
        {
            var name = Encoding.ASCII.GetBytes(channel);
            foreach (var sub in Subs.ToArray())
            {
                if (sub.Side != side || sub.Channel != channel) continue;
                fixed (byte* c = name)
                fixed (byte* d = data)
                {
                    var line = new HiddenLines.NativeLine
                    {
                        Size = (uint)sizeof(HiddenLines.NativeLine), Side = side, From = from, Connection = 0x81,
                        Entity = entity, Account = 777,
                        Channel = new NativeStr { Ptr = c, Len = (nuint)name.Length },
                        Data = new NativeStr { Ptr = d, Len = (nuint)data.Length },
                    };
                    ((delegate* unmanaged[Cdecl]<HiddenLines.NativeLine*, void*, void>)sub.Fn)(&line, (void*)sub.User);
                }
            }
        }

        private static byte[] Copy(NativeStr s) => s.Len == 0 ? [] : new ReadOnlySpan<byte>(s.Ptr, (int)s.Len).ToArray();

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int FindPlayer(uint entity, Chat.NativePlayer* player)
        {
            if (entity != 12) return 2;
            *player = default;
            player->Size = (uint)sizeof(Chat.NativePlayer);
            player->Entity = entity;
            "Guest"u8.CopyTo(new Span<byte>(player->Name, 63));
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Send(ulong owner, NativeStr channel, NativeStr data)
        {
            var f = _current!;
            if (f.Result == 0) f.Sent.Add((owner, channel.ToString(), Copy(data)));
            return f.Result;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int SendTo(ulong owner, uint to, NativeStr channel, NativeStr data)
        {
            var f = _current!;
            if (f.Result == 0) f.SentTo.Add((to, channel.ToString(), Copy(data)));
            return f.Result;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Subscribe(ulong owner, uint side, uint flags, NativeStr channel,
            delegate* unmanaged[Cdecl]<HiddenLines.NativeLine*, void*, void> fn, void* user, ulong* handle)
        {
            var f = _current!;
            var h = ++f._next;
            f.SubOwners.Add(owner);
            f.Subs.Add((h, side, flags, channel.ToString(), (nint)fn, (nint)user));
            f.Subscribed?.Invoke();
            *handle = h;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Unsubscribe(ulong handle) => _current?.Subs.RemoveAll(s => s.Handle == handle) > 0 ? 0 : 2;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Status(HiddenLines.NativeStatus* status) => 0;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Refuse(uint side, uint refused)
        {
            _current!.Refused.Add((side, refused));
            return 0;
        }
    }
}

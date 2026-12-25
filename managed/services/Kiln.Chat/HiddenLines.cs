// SPDX-License-Identifier: MIT
// Hidden lines between the two halves of a mod (kiln.chat's hidden_* members, since 1.0; docs/kiln/services/chat.md "Hidden
// lines"). The native service does the work; this is its C# side, and the server's setting (chat.json "hiddenLines").
// The wire form is that of GreeneyeDS's MIT mods (Copyright (c) 2026 Greeneye0), so a port and the original still
// understand each other.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>Who sent a <see cref="HiddenLine"/>. Since 1.0.</summary>
public enum HiddenLineOrigin
{
    /// <summary>Another player's game. On a server every line is one.</summary>
    Player = 0,
    /// <summary>This game's own message, come back through the server.</summary>
    Echo = 1,
    /// <summary>In this player's own name, but not sent through Kiln by this game: the server's answer. A mod for another
    /// loader in the same game that sends on the same channel reads so too.</summary>
    Server = 2,
}

/// <summary>Whether hidden lines work on one side (<see cref="HiddenLines.Status"/>). Since 1.0.</summary>
public enum HiddenLinesState
{
    /// <summary>They work.</summary>
    Works = 0,
    /// <summary>Client: in no world. Server: this game hosts no world.</summary>
    NotInGame = 1,
    /// <summary>The server refuses hidden lines (its chat.json).</summary>
    Refused = 2,
    /// <summary>Not on this game build, not on this Kiln, or not on this side (a dedicated server has no game client).</summary>
    Unsupported = 3,
}

/// <summary>Where hidden lines stand (<see cref="HiddenLines.Status"/>). Since 1.0.</summary>
/// <param name="Client">Sending and receiving in this game client.</param>
/// <param name="ClientReason">Why <paramref name="Client"/> is not <see cref="HiddenLinesState.Works"/>; "" when it is.</param>
/// <param name="Server">The server running in this process.</param>
/// <param name="ServerReason">Why <paramref name="Server"/> is not <see cref="HiddenLinesState.Works"/>; "" when it is.</param>
/// <param name="Waiting">Lines waiting to go out.</param>
/// <param name="Sent">Lines sent since the game started.</param>
/// <param name="Received">Messages handed to a mod.</param>
/// <param name="Dropped">Lines and half messages dropped: refused, floods, broken parts.</param>
public sealed record HiddenLinesStatus(HiddenLinesState Client, string ClientReason, HiddenLinesState Server, string ServerReason,
    int Waiting, long Sent, long Received, long Dropped);

/// <summary>One hidden message that arrived (<see cref="HiddenLines.On"/>, <see cref="HiddenLines.OnServer"/>). Everything in
/// it came from another machine: check it before you use it. Since 1.0.</summary>
public sealed class HiddenLine
{
    private string? _text;

    internal HiddenLine(string channel, ReadOnlyMemory<byte> data, HiddenLineOrigin origin, bool onServer, EntityId sender,
        string senderName, uint connection, ulong account)
    {
        Channel = channel;
        Data = data;
        Origin = origin;
        OnServer = onServer;
        Sender = sender;
        SenderName = senderName;
        Connection = connection;
        AccountId = account;
    }

    /// <summary>The channel it was sent on.</summary>
    public string Channel { get; }

    /// <summary>The message's bytes, whole. Yours to keep.</summary>
    public ReadOnlyMemory<byte> Data { get; }

    /// <summary><see cref="Data"/> read as UTF-8.</summary>
    public string Text => _text ??= Encoding.UTF8.GetString(Data.Span);

    /// <summary>Another player, this game itself, or the server.</summary>
    public HiddenLineOrigin Origin { get; }

    /// <summary>True when a player's line reached the server here; false when this game client got it.</summary>
    public bool OnServer { get; }

    /// <summary>The sender's player entity, the same id on the server and on every client; <see cref="EntityId.None"/> when
    /// this side does not know it. For an <see cref="HiddenLineOrigin.Echo"/> and a <see cref="HiddenLineOrigin.Server"/>
    /// line it is this game's own player.</summary>
    public EntityId Sender { get; }

    /// <summary>The sender's name; "" when this side does not know it (on a client also for this game's own player).</summary>
    public string SenderName { get; }

    /// <summary>The connection handle the server stamped the line with.</summary>
    public uint Connection { get; }

    /// <summary>The sender's account id hash, as chat lines carry it.</summary>
    public ulong AccountId { get; }
}

/// <summary>Hidden lines: short messages between the client half and the server half of a mod, or between the mod on two
/// players' games, that travel as chat lines the chat window never shows. They cross a server that does not have the mod,
/// and one without Kiln, and they work with text chat turned off.
/// <para><b>Hidden is not secret.</b> Every player's game gets every line, and any program on those computers can read it.
/// Never send a password, a key, an address or anything else private. A player without Kiln or the mod sees no text, but
/// may see an empty chat line.</para>
/// <para>Use them when <c>Kiln.Network</c> cannot reach the other side; with Kiln on the server, <c>Kiln.Network</c> is
/// faster, private between you and the server, and has no such limits. A message is cut into several lines when it is long,
/// and a game client sends only a few lines a second (more at once after a quiet moment), so send little and seldom.</para>
/// Since 1.0.</summary>
/// <example><code>
/// // the server half answers; on a game that hosts, both halves run
/// if (Capabilities.Is("kiln.chat"))
///     HiddenLines.OnServer("mymod", line => HiddenLines.SendTo(line.Sender, "mymod", "pong"), keep: true);
/// // the client half listens, and later asks
/// if (Capabilities.Is("chat.hidden"))
/// {
///     HiddenLines.On("mymod", line => { if (line.Origin == HiddenLineOrigin.Server) Log.Info(line.Text); });
///     // in a world:
///     HiddenLines.Send("mymod", "ping");
/// }
/// </code></example>
public static unsafe class HiddenLines
{
    /// <summary>The longest channel name. A channel is 1 to 32 printable ASCII characters without spaces.</summary>
    public const int MaxChannelLength = 32;

    /// <summary>The most bytes in one message.</summary>
    public const int MaxBytes = 4096;

    internal const string HandshakeKey = "kiln.hidden";  // a server's handshake: "off" when it refuses hidden lines
    private const uint SideServer = 0, SideClient = 1, Keep = 1;
    private const int Ok = 0, NotFound = 2, Unavailable = 3, BufferTooSmall = 5, Revoked = 6, FaultLimit = 5;

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeLine
    {
        public uint Size, Side, From, Connection, Entity, Reserved;
        public ulong Account;
        public NativeStr Channel, Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStatus
    {
        public uint Size;
        public byte Client, Server;
        public ushort Reserved;
        public uint Waiting, Reserved2;
        public ulong Sent, Received, Dropped;
        public fixed byte ClientReason[128];
        public fixed byte ServerReason[128];
    }

    private sealed class Listener
    {
        public required long Id;
        public required Action<HiddenLine> Handler;
        public ModContext? Owner;
        public ulong Handle;  // the native subscription
        public int Faults;
    }

    private sealed class Subscription(Listener? listener) : IDisposable
    {
        public void Dispose()
        {
            if (listener is not null) Remove(listener);
        }
    }

    private static readonly object Lock = new();
    private static readonly Dictionary<long, Listener> Listeners = new();
    private static long _nextId;

    static HiddenLines()
    {
        ModCalls.OnRetire(mod =>
        {
            Listener[] gone;
            lock (Lock) gone = Listeners.Values.Where(l => ReferenceEquals(l.Owner, mod)).ToArray();
            foreach (var l in gone) Remove(l);
        });
    }

    /// <summary>Whether hidden lines work here now, and why not. Read it before you count on them: a server can refuse them,
    /// and a dedicated server has no game client. Since 1.0.</summary>
    [AnyThread]
    public static HiddenLinesStatus Status
    {
        get
        {
            var t = Chat.HiddenTable();
            NativeStatus s = default;
            s.Size = (uint)sizeof(NativeStatus);
            if (t == null || t->HiddenStatus(&s) != Ok)
                return new HiddenLinesStatus(HiddenLinesState.Unsupported, "kiln.chat with hidden lines is not loaded",
                    HiddenLinesState.Unsupported, "kiln.chat with hidden lines is not loaded", 0, 0, 0, 0);
            return new HiddenLinesStatus((HiddenLinesState)s.Client, Text(s.ClientReason, 128), (HiddenLinesState)s.Server,
                Text(s.ServerReason, 128), (int)s.Waiting, (long)s.Sent, (long)s.Received, (long)s.Dropped);
        }
    }

    /// <summary>A game client's message to everyone on the server, this game included (it comes back as
    /// <see cref="HiddenLineOrigin.Echo"/>). It is queued and leaves within moments. Since 1.0.</summary>
    /// <param name="channel">A name for your mod, at most <see cref="MaxChannelLength"/> characters; anyone can listen on it.</param>
    /// <param name="data">At most <see cref="MaxBytes"/> bytes. One line of text reaches Greeneye's mods as it is.</param>
    /// <returns>False when it was not queued: in no world, a server that refuses, a game build without them, or too many of
    /// your lines already waiting (<see cref="Status"/>).</returns>
    /// <exception cref="ArgumentException">The channel is not a channel name, or the message is too long.</exception>
    [ClientOnly]
    [AnyThread]
    public static bool Send(string channel, ReadOnlySpan<byte> data)
    {
        Check(channel, data.Length);
        var t = Chat.HiddenTable();
        if (t == null || !ModCalls.TryCaller("HiddenLines.Send", out var caller)) return false;
        var name = Encoding.ASCII.GetBytes(channel);
        fixed (byte* c = name)
        fixed (byte* d = data)
            return Sent(t->HiddenSend(caller?.Owner ?? 0, new NativeStr { Ptr = c, Len = (nuint)name.Length },
                new NativeStr { Ptr = d, Len = (nuint)data.Length }), "HiddenLines.Send");
    }

    /// <inheritdoc cref="Send(string, ReadOnlySpan{byte})"/>
    [ClientOnly]
    [AnyThread]
    public static bool Send(string channel, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Send(channel, Encoding.UTF8.GetBytes(text));
    }

    /// <summary>A server's message to one player. Each player gets it in their own name, so it reads there as
    /// <see cref="HiddenLineOrigin.Server"/>. Since 1.0.</summary>
    /// <returns>False when it was not queued: the player is not connected, the server refuses hidden lines, this game hosts no
    /// world, or too many of your lines are waiting.</returns>
    /// <exception cref="ArgumentException">The channel is not a channel name, or the message is too long.</exception>
    [ServerOnly]
    [AnyThread]
    public static bool SendTo(EntityId player, string channel, ReadOnlySpan<byte> data) =>
        !player.IsNone && ServerSend(player.Value, channel, data, "HiddenLines.SendTo");

    /// <inheritdoc cref="SendTo(EntityId, string, ReadOnlySpan{byte})"/>
    [ServerOnly]
    [AnyThread]
    public static bool SendTo(EntityId player, string channel, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return SendTo(player, channel, Encoding.UTF8.GetBytes(text));
    }

    /// <summary>A server's message to every connected player. Since 1.0.</summary>
    /// <returns>False when it was not queued: the server refuses hidden lines, this game hosts no world, or too many of your
    /// lines are waiting.</returns>
    /// <exception cref="ArgumentException">The channel is not a channel name, or the message is too long.</exception>
    [ServerOnly]
    [AnyThread]
    public static bool Broadcast(string channel, ReadOnlySpan<byte> data) => ServerSend(0, channel, data, "HiddenLines.Broadcast");

    /// <inheritdoc cref="Broadcast(string, ReadOnlySpan{byte})"/>
    [ServerOnly]
    [AnyThread]
    public static bool Broadcast(string channel, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Broadcast(channel, Encoding.UTF8.GetBytes(text));
    }

    /// <summary>The messages of one channel that reach this game client: other players', your own coming back, and the
    /// server's. The handler runs on the game client's world thread, after its step. Dispose the result to stop; it stops by
    /// itself when your mod unloads. From the first call on, this game keeps every hidden line out of its chat. On a dedicated
    /// server nothing ever arrives, so a mod for both sides may call it anyway. Since 1.0.</summary>
    /// <exception cref="ArgumentException">The channel is not a channel name.</exception>
    /// <exception cref="KilnUnavailableException">This game build or this Kiln has no hidden lines (<c>chat.hidden</c>).</exception>
    [ClientOnly]
    [AnyThread]
    [RequiresCapability(Chat.Caps.Hidden)]
    public static IDisposable On(string channel, Action<HiddenLine> handler) =>
        Listen("HiddenLines.On", Chat.Caps.Hidden, SideClient, 0, channel, handler);

    /// <summary>The messages of one channel that players send to this server (dedicated, or the world this game hosts). The
    /// handler runs on the tick thread. With <paramref name="keep"/> the server keeps those lines to itself; otherwise every
    /// player's game gets them too, as it would without you. Since 1.0.</summary>
    /// <exception cref="ArgumentException">The channel is not a channel name.</exception>
    /// <exception cref="KilnUnavailableException">This Kiln cannot read a server's chat lines on this game build.</exception>
    [ServerOnly]
    [AnyThread]
    [RequiresCapability(Chat.Caps.Service)]
    public static IDisposable OnServer(string channel, Action<HiddenLine> handler, bool keep = false) =>
        Listen("HiddenLines.OnServer", Chat.Caps.Service, SideServer, keep ? Keep : 0, channel, handler);

    // asKiln: Kiln's own listener, whichever mod's call leads here, so it stays when that mod unloads.
    private static IDisposable Listen(string api, string capability, uint side, uint flags, string channel, Action<HiddenLine> handler,
        bool asKiln = false)
    {
        Check(channel, 0);
        ArgumentNullException.ThrowIfNull(handler);
        var t = Chat.HiddenTable();
        if (t == null)
        {
            Chat.Rows.Ensure();
            throw ServiceCaps.Unavailable(capability, $"{api}: this Kiln has no hidden lines");
        }
        // A late call (code of a mod that already unloaded) adds nothing; an unload racing the add takes it back.
        ModContext? owner = null;
        if (!asKiln && !ModCalls.TryCaller(api, out owner, handler)) return new Subscription(null);
        var listener = new Listener { Id = Interlocked.Increment(ref _nextId), Handler = handler, Owner = owner };
        var name = Encoding.ASCII.GetBytes(channel);
        if (!ModCalls.Register(owner, () => Add(t, listener, capability, side, flags, name, api), () => Remove(listener)))
            return new Subscription(null);
        return new Subscription(listener);
    }

    private static void Add(Chat.TableHidden* t, Listener listener, string capability, uint side, uint flags, byte[] channel, string api)
    {
        lock (Lock) Listeners[listener.Id] = listener;  // before the native add: a message may come at once
        ulong handle = 0;
        int rc;
        fixed (byte* c = channel)
            rc = t->HiddenSubscribe(listener.Owner?.Owner ?? 0, side, flags, new NativeStr { Ptr = c, Len = (nuint)channel.Length },
                &OnNative, (void*)(nint)listener.Id, &handle);
        if (rc != Ok)
        {
            lock (Lock) Listeners.Remove(listener.Id);
            if (rc == Revoked) return;
            Chat.Rows.Ensure();
            throw ServiceCaps.Unavailable(capability, $"{api}: hidden lines are not available (kiln error {rc})");
        }
        bool gone;  // removed meanwhile (a message came at once and its handler failed too often): nothing may stay behind
        lock (Lock)
        {
            listener.Handle = handle;
            gone = !Listeners.ContainsKey(listener.Id);
        }
        if (gone) t->HiddenUnsubscribe(handle);
    }

    private static void Remove(Listener listener)
    {
        ulong handle;
        lock (Lock)
        {
            if (!Listeners.Remove(listener.Id)) return;
            handle = listener.Handle;
        }
        var t = Chat.HiddenTable();
        if (t != null && handle != 0) t->HiddenUnsubscribe(handle);  // 0: Add is still at it and takes it back
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnNative(NativeLine* line, void* user)
    {
        try
        {
            Listener? listener;
            lock (Lock) Listeners.TryGetValue((long)(nint)user, out listener);
            if (listener is not null) Deliver(listener, Read(line));
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Error, $"kiln.chat: hidden line dispatch threw: {e}");
        }
    }

    private static void Deliver(Listener listener, HiddenLine line)
    {
        if (ModCalls.Invoke(listener.Owner, () => listener.Handler(line), "HiddenLines handler", skipUnavailable: true)) return;
        if (Interlocked.Increment(ref listener.Faults) != FaultLimit) return;
        Remove(listener);
        Backend.Current.Log(0, LogLevel.Error,
            $"kiln.chat: a hidden-line handler of {ModCalls.OwnerName(listener.Owner)} failed {FaultLimit} times and was removed");
    }

    private static HiddenLine Read(NativeLine* m)
    {
        var onServer = m->Side == SideServer;
        var entity = new EntityId(m->Entity);
        return new HiddenLine(m->Channel.ToString(), Bytes(m->Data), (HiddenLineOrigin)m->From, onServer, entity,
            NameOf(entity, onServer), m->Connection, m->Account);
    }

    private static byte[] Bytes(NativeStr s) =>
        s.Ptr == null || s.Len == 0 ? [] : new ReadOnlySpan<byte>(s.Ptr, checked((int)s.Len)).ToArray();

    // The sender's name, as this side knows players: the server's chat record, a client's roster.
    private static string NameOf(EntityId entity, bool onServer)
    {
        if (entity.IsNone) return "";
        try
        {
            if (onServer) return Chat.FindPlayer(entity)?.Name ?? "";
            if (!Client.TryGetOtherPlayers(out var others)) return "";
            foreach (var p in others)
                if (p.Entity == entity) return p.Name;
            return "";
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or KilnUnavailableException)
        {
            return "";  // the line still arrives
        }
    }

    private static bool ServerSend(uint to, string channel, ReadOnlySpan<byte> data, string api)
    {
        Check(channel, data.Length);
        var t = Chat.HiddenTable();
        if (t == null || !ModCalls.TryCaller(api, out var caller)) return false;
        var name = Encoding.ASCII.GetBytes(channel);
        fixed (byte* c = name)
        fixed (byte* d = data)
            return Sent(t->HiddenSendTo(caller?.Owner ?? 0, to, new NativeStr { Ptr = c, Len = (nuint)name.Length },
                new NativeStr { Ptr = d, Len = (nuint)data.Length }), api);
    }

    private static bool Sent(int rc, string api) => rc switch
    {
        Ok => true,
        NotFound or Unavailable or BufferTooSmall or Revoked => false,
        _ => throw new InvalidOperationException($"{api} failed (kiln error {rc})"),
    };

    private static void Check(string channel, int bytes)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (!IsChannel(channel))
            throw new ArgumentException($"a channel is 1 to {MaxChannelLength} printable ASCII characters without spaces", nameof(channel));
        if (bytes > MaxBytes) throw new ArgumentException($"a hidden message holds at most {MaxBytes} bytes, not {bytes}");
    }

    internal static bool IsChannel(string channel)
    {
        if (channel.Length is 0 or > MaxChannelLength) return false;
        foreach (var c in channel)
            if (c is < '!' or > '~') return false;
        return true;
    }

    private static string Text(byte* p, int max)
    {
        var n = 0;
        while (n < max && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n);
    }

    // ---- the server's setting (chat.json "hiddenLines") and what the server a client joined says ----

    private static bool? _applied;
    private static bool _announced;
    private static long _nextLook;

    /// <summary>Kiln.Chat's start: the setting applied now and whenever chat.json changes, and a joined server's answer.</summary>
    internal static void Start()
    {
        ServiceTick.Add("kiln hidden lines", static (in TickInfo _) =>
        {
            // chat.json is looked at once a second, as often as its watcher looks at the file
            var now = Environment.TickCount64;
            if (now < _nextLook) return;
            _nextLook = now + 1000;
            ApplySetting();
        });
        NetHiddenFallback.Carrier = new NetworkCarrier();  // Kiln.Network's channels that asked (UseHiddenLines)
        ApplySetting();
        Network.ServerReady += static peer => Follow(peer.Properties);
        Network.Disconnected += static _ => Follow(null);
        if (Network.Server is { State: NetPeerState.Ready } joined) Follow(joined.Properties);
    }

    internal static void ApplySetting()
    {
        var refused = ChatConfig.HiddenLines == false;
        if (_applied == refused) return;
        // Told to joining clients only once the setting is off: the default adds nothing to the handshake.
        if (refused && !_announced)
        {
            _announced = true;
            Network.SetHandshakeProperty(HandshakeKey, static () => ChatConfig.HiddenLines == false ? "off" : "");
        }
        var t = Chat.HiddenTable();
        if (t != null && t->HiddenRefuse(SideServer, refused ? 1u : 0u) == Ok) _applied = refused;
    }

    internal static void Follow(IReadOnlyDictionary<string, string>? server)
    {
        var refused = server is not null && server.TryGetValue(HandshakeKey, out var value) && value == "off";
        var t = Chat.HiddenTable();
        if (t != null) t->HiddenRefuse(SideClient, refused ? 1u : 0u);
    }

    // Kiln.Network's messages as hidden lines on a channel of their own. Listening is Kiln's, not the asking mod's: it
    // stays when that mod unloads. A send is the sending mod's, so its waiting lines go with it.
    internal sealed class NetworkCarrier : NetHiddenFallback.ICarrier
    {
        private readonly object _gate = new();
        private IDisposable? _listening;

        public void Listen()
        {
            lock (_gate)
            {
                if (_listening is not null) return;
                try
                {
                    _listening = HiddenLines.Listen("NetChannel.UseHiddenLines", Chat.Caps.Hidden, SideClient, 0,
                        NetHiddenFallback.Lines, static line =>
                        {
                            if (line.Origin == HiddenLineOrigin.Player) NetHiddenFallback.Receive(line.Data, line.Sender);
                        }, asKiln: true);
                }
                catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
                {
                    Backend.Current.Log(0, LogLevel.Warn,
                        $"kiln.chat: Kiln.Network cannot use hidden lines here ({e.Message})");
                    _listening = new Subscription(null);  // said once
                }
            }
        }

        public bool Send(byte[] message) => HiddenLines.Send(NetHiddenFallback.Lines, message);
    }

    internal static void ResetForTests()
    {
        lock (Lock) Listeners.Clear();
        _applied = null;
        _announced = false;
        _nextLook = 0;
    }
}

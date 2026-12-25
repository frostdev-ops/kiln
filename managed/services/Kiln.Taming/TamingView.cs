// SPDX-License-Identifier: MIT
// Taming progress on the owner channel (dossier 19e 5.4, as Kiln.Pets' owner view 19d 4.8): the server sends each owner in
// game a full snapshot of their own taming attempts on the channel kiln:taming (never anyone else's, never to all; v2 since
// dev.32 displayname-reg also the target's name, to a game whose hello says it reads v2, v1 to every other):
// each attempt's id, definition, state, step index, revision and server challenge (what a client UI echoes back through its
// mod's own request path), the time left and bounded summaries of the costs spent. Bounded binary snapshots, a fresh random
// session token per join and a strictly increasing sequence within it; the owner's game keeps the newest one
// (TamingClient). A view never changes gameplay: every request is checked again on the server.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Kiln;

/// <summary>A cost an attempt spent, as its owner's view summarizes it. Since 0.2.0-dev.32.</summary>
/// <param name="Item">The item.</param>
/// <param name="Taken">Items taken, or durability units for a tool.</param>
/// <param name="State">Committed or uncertain.</param>
public sealed record TamingCostView(ItemId Item, int Taken, CostState State)
{
    /// <summary>The name players see for <see cref="Item"/>, as <c>ItemInfo.DisplayName</c> gives it on this side (a game
    /// client: the game's text in its language), else Kiln's shipped name, the mod's name or one made from its id; "Nothing"
    /// for no item. Never null or empty. Since 0.2.0-dev.32.</summary>
    /// <remarks>Any thread; never waits.</remarks>
    public string DisplayName => Item.IsNone ? DisplayNames.NoItem : ItemNames.Of(Item).Name;
    /// <summary>Where <see cref="DisplayName"/> comes from (<see cref="DisplayNameSource.Derived"/> for no item). Since
    /// 0.2.0-dev.32.</summary>
    public DisplayNameSource DisplayNameSource => Item.IsNone ? DisplayNameSource.Derived : ItemNames.Of(Item).Source;
}

/// <summary>One attempt in its owner's view. Since 0.2.0-dev.32.</summary>
public sealed record TamingAttemptView
{
    /// <summary>The attempt.</summary>
    public TameAttemptId Attempt { get; init; }
    /// <summary>Its definition's id.</summary>
    public string Definition { get; init; } = "";
    /// <summary>Where it is.</summary>
    public TamingState State { get; init; }
    /// <summary>Steps done.</summary>
    public int CompletedSteps { get; init; }
    /// <summary>Steps in all.</summary>
    public int TotalSteps { get; init; }
    /// <summary>The next step's kind (feed, weaken, tool, native); empty when every step is done.</summary>
    public string NextStep { get; init; } = "";
    /// <summary>The attempt's revision (the token's expected revision).</summary>
    public ulong Revision { get; init; }
    /// <summary>The server's challenge for the next request (the token's).</summary>
    public Guid StepChallenge { get; init; }
    /// <summary>Simulation time until it expires (zero once it is over).</summary>
    public TimeSpan TimeLeft { get; init; }
    /// <summary>The target's server entity id: informational, never an entity to resolve on a client.</summary>
    public uint Target { get; init; }
    /// <summary>The costs spent (at most 16 shown).</summary>
    public IReadOnlyList<TamingCostView> Spent { get; init; } = [];
    /// <summary>Refunds Kiln holds for this owner's return (<see cref="TamingDefinition.HoldRefunds"/>).</summary>
    public int HeldRefunds { get; init; }

    private readonly string? _name;
    private readonly DisplayNameSource _source;

    /// <summary>The name players see for the target creature, never null or empty (since 0.2.0-dev.32, <c>kiln:taming</c>
    /// v2): the server's name of it when the attempt began (<c>CreatureInfo.DisplayName</c> there: Kiln's creature catalog,
    /// else one made from its template's debug name). A server that sends v1 (0.2.0-dev.32 beta 2 and older) names no
    /// target: then it is a name made from <see cref="Target"/> ("Entity 000001f4"), and <see cref="DisplayNameSource"/> is
    /// <see cref="DisplayNameSource.Derived"/>. Setting it null or blank leaves that name.</summary>
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public string DisplayName
    {
        get => _name ?? DisplayNames.Derived(null, Target == 0 ? null : $"entity_{Target:x8}");
        init => _name = DisplayNames.Clean(value);
    }

    /// <summary>Where <see cref="DisplayName"/> comes from (the server's source of it; <see cref="DisplayNameSource.Derived"/>
    /// when the view names no target). Since 0.2.0-dev.32.</summary>
    public DisplayNameSource DisplayNameSource
    {
        get => _name is null ? DisplayNameSource.Derived : _source;
        init => _source = value;
    }

    /// <summary>The name as given (null: none), what kiln:taming v2 carries.</summary>
    internal string? GivenName => _name;

    /// <summary>The token a request made on this view names (<c>TamingRequest.New(view.Token)</c>), as
    /// <see cref="TamingProgress.Token"/> gives it: a request made on a view the attempt moved on from is <c>StaleStep</c>.
    /// Since 0.2.0-dev.32.</summary>
    public TamingToken Token => new(StepChallenge, Revision, CompletedSteps);
}

/// <summary>An owner's whole view of their taming attempts, as one snapshot. Since 0.2.0-dev.32.</summary>
/// <param name="WorldEpoch">The server world session.</param>
/// <param name="CharacterSession">The owner's join (a fresh random token each time).</param>
/// <param name="Sequence">Strictly increasing within the session.</param>
/// <param name="Attempts">The attempts that run, and those that ended in the last few seconds (at most 16).</param>
public sealed record TamingOwnerView(ulong WorldEpoch, ulong CharacterSession, ulong Sequence, IReadOnlyList<TamingAttemptView> Attempts);

/// <summary>Whether this game's view of its own taming attempts is current. Since 0.2.0-dev.32.</summary>
public enum TamingViewState
{
    /// <summary>No view: not in a world, no attempt, or the server sends none.</summary>
    Disconnected = 0,
    /// <summary>The view is the server's, and fresh.</summary>
    Current = 1,
    /// <summary>No keepalive for 3 s while attempts ran: the view is old.</summary>
    Stale = 2,
}

/// <summary>The wire codec of kiln:taming (message 1: the owner's view). Bounds are checked before anything is allocated.
/// v1 (dev.32 betas): its first byte 1. v2 (dev.32 displayname-reg): its first byte 2, and each attempt's entry ends with the
/// target's name and its source. A v1 reader refuses a v2 view ("protocol"), so a server writes v2 only to a game whose
/// hello says it reads it (handshake property <see cref="ViewProperty"/>), v1 to every other; a v2 reader reads both.</summary>
internal static class TamingViewCodec
{
    public const byte Protocol = 1;
    /// <summary>v1: what every Kiln with kiln:taming reads.</summary>
    public const byte Protocol1 = 1;
    /// <summary>v2: v1 and the target's name (since 0.2.0-dev.32 final).</summary>
    public const byte Protocol2 = 2;
    /// <summary>The newest this Kiln writes and reads.</summary>
    public const byte Latest = Protocol2;
    /// <summary>The handshake property a game reading v2 sends in its hello: the newest view it reads ("2"). None: v1.</summary>
    public const string ViewProperty = "kiln.taming.view";
    public const ushort ViewMessage = 1;
    public const int MaxBytes = 16 * 1024, MaxAttempts = 16, MaxSpent = 16, MaxEntryBytes = 640, MaxDefinitionBytes = 128, MaxKindBytes = 16,
        MaxNameBytes = 128;

    /// <summary>The view a peer's game reads, from its handshake properties: v2 when it says 2 or more, else v1 (a game
    /// of 0.2.0-dev.32 beta 2 or older sends no such property).</summary>
    public static byte ProtocolOf(IReadOnlyDictionary<string, string> properties) =>
        properties.TryGetValue(ViewProperty, out var v) &&
        byte.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= Protocol2
            ? Latest : Protocol1;
    /// <summary>The most time an attempt can have left (its maxAttemptSeconds is at most 3600): a view saying more is
    /// malformed, refused before a TimeSpan is made of it.</summary>
    public const double MaxSecondsLeft = 3600;

    /// <summary>The view as <paramref name="protocol"/> has it (v1 by default: what every Kiln reads).</summary>
    public static byte[] Write(TamingOwnerView v, byte protocol = Protocol1)
    {
        if (protocol is not (Protocol1 or Protocol2)) throw new ArgumentOutOfRangeException(nameof(protocol), "kiln:taming has v1 and v2");
        if (v.Attempts.Count > MaxAttempts) throw new ArgumentException($"at most {MaxAttempts} attempts in a view");
        var w = new NetWriter(256);
        w.Byte(protocol).UInt64(v.WorldEpoch).UInt64(v.CharacterSession).UInt64(v.Sequence).Byte((byte)v.Attempts.Count);
        var e = new NetWriter(MaxEntryBytes);
        Span<byte> id = stackalloc byte[16];
        foreach (var a in v.Attempts)
        {
            if (a.Spent.Count > MaxSpent) throw new ArgumentException($"at most {MaxSpent} costs per attempt");
            e.Clear();
            a.Attempt.Value.TryWriteBytes(id);
            e.Raw(id);
            Str(e, a.Definition, MaxDefinitionBytes);
            e.Byte((byte)a.State).UInt16((ushort)Math.Clamp(a.CompletedSteps, 0, ushort.MaxValue)).UInt16((ushort)Math.Clamp(a.TotalSteps, 0, ushort.MaxValue));
            Str(e, a.NextStep, MaxKindBytes);
            a.StepChallenge.TryWriteBytes(id);
            e.UInt64(a.Revision).Raw(id).Double(Math.Clamp(a.TimeLeft.TotalSeconds, 0, MaxSecondsLeft)).UInt32(a.Target);
            e.UInt16((ushort)Math.Clamp(a.HeldRefunds, 0, ushort.MaxValue)).Byte((byte)a.Spent.Count);
            foreach (var c in a.Spent) e.UInt32(c.Item.Value).Int32(c.Taken).Byte((byte)c.State);
            if (protocol >= Protocol2)
            {
                Str(e, a.GivenName ?? "", MaxNameBytes);
                e.Byte(a.GivenName is null ? (byte)DisplayNameSource.Derived : (byte)a.DisplayNameSource);
            }
            if (e.Length > MaxEntryBytes) throw new ArgumentException($"an attempt entry is at most {MaxEntryBytes} bytes");
            w.UInt16((ushort)e.Length).Raw(e.WrittenSpan);
        }
        if (w.Length > MaxBytes) throw new ArgumentException($"a view is at most {MaxBytes} bytes");
        return w.ToArray();
    }

    private static void Str(NetWriter w, string s, int max)
    {
        var bytes = Encoding.UTF8.GetBytes(s ?? "");
        if (bytes.Length > max)
        {
            var n = max;
            while (n > 0 && (bytes[n] & 0xC0) == 0x80) n--;   // never inside a UTF-8 sequence
            bytes = bytes[..n];
        }
        w.Byte((byte)bytes.Length).Raw(bytes);
    }

    /// <summary>Reads a view, or null with why it was refused (oversized, malformed, an unknown protocol, a value out of range).</summary>
    public static TamingOwnerView? Read(ReadOnlySpan<byte> data, out string? error)
    {
        error = null;
        if (data.Length > MaxBytes) { error = "oversized"; return null; }
        var r = new Reader(data);
        try
        {
            var protocol = r.U8();
            if (protocol is not (Protocol1 or Protocol2)) { error = "protocol"; return null; }
            var epoch = r.U64();
            var session = r.U64();
            var seq = r.U64();
            var count = r.U8();
            if (count > MaxAttempts) { error = "too many attempts"; return null; }
            if (session == 0) { error = "no session"; return null; }
            var list = new List<TamingAttemptView>(count);
            for (var i = 0; i < count; i++)
            {
                var len = r.U16();
                if (len > MaxEntryBytes) { error = "entry too large"; return null; }
                var er = new Reader(r.Take(len));
                var attempt = new Guid(er.Take(16));
                var def = er.Str(MaxDefinitionBytes);
                var state = er.U8();
                if (state > (byte)TamingState.Expired) { error = "value out of range"; return null; }
                var done = er.U16();
                var total = er.U16();
                var next = er.Str(MaxKindBytes);
                var revision = er.U64();
                var challenge = new Guid(er.Take(16));
                var left = er.F64();
                if (!double.IsFinite(left) || left < 0) { error = "time not finite"; return null; }
                if (left > MaxSecondsLeft) { error = "time out of range"; return null; }
                var target = er.U32();
                var held = er.U16();
                var n = er.U8();
                if (n > MaxSpent) { error = "too many costs"; return null; }
                var spent = new List<TamingCostView>(n);
                for (var k = 0; k < n; k++)
                {
                    var item = er.U32();
                    var taken = er.I32();
                    var cs = er.U8();
                    if (cs > (byte)CostState.Uncertain) { error = "value out of range"; return null; }
                    spent.Add(new TamingCostView(new ItemId(item), taken, (CostState)cs));
                }
                string? name = null;
                var source = DisplayNameSource.Derived;
                if (protocol >= Protocol2)
                {
                    name = er.Str(MaxNameBytes);
                    var ns = er.U8();
                    if (ns > (byte)DisplayNameSource.Mod) { error = "value out of range"; return null; }
                    source = (DisplayNameSource)ns;
                }
                if (!er.End) { error = "entry has trailing bytes"; return null; }
                list.Add(new TamingAttemptView
                {
                    Attempt = new TameAttemptId(attempt), Definition = def, State = (TamingState)state, CompletedSteps = done, TotalSteps = total, NextStep = next,
                    Revision = revision, StepChallenge = challenge, TimeLeft = TimeSpan.FromSeconds(left), Target = target, HeldRefunds = held, Spent = spent.AsReadOnly(),
                    DisplayName = name, DisplayNameSource = source,
                });
            }
            if (!TransportPadding.Is(r.Rest)) { error = "trailing bytes"; return null; }
            return new TamingOwnerView(epoch, session, seq, list.AsReadOnly());
        }
        catch (FormatException e)
        {
            error = e.Message;
            return null;
        }
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _d = data;
        private int _p;
        public bool End => _p == _d.Length;
        public ReadOnlySpan<byte> Rest => _d[_p..];

        public ReadOnlySpan<byte> Take(int n)
        {
            if (n < 0 || _p + n > _d.Length) throw new FormatException("truncated");
            var s = _d.Slice(_p, n);
            _p += n;
            return s;
        }

        public byte U8() => Take(1)[0];
        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        public double F64() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));

        public string Str(int max)
        {
            var n = U8();
            if (n > max) throw new FormatException("string too long");   // checked before decoding
            return Encoding.UTF8.GetString(Take(n));
        }
    }
}

/// <summary>The client's cache of its owner's view: the server's latest snapshot by strictly increasing sequence within one
/// session; a new session's snapshot only after the cache was cleared or went stale; stale after 3 s without one while
/// attempts ran; cleared on disconnect. Readers get one immutable snapshot.</summary>
internal sealed class TamingViewCache
{
    public const double StaleSeconds = 3;
    private TamingOwnerView? _view;
    private double _at = double.NegativeInfinity;
    private TamingViewState _state = TamingViewState.Disconnected;

    public TamingOwnerView? View => Volatile.Read(ref _view);
    public TamingViewState State => _state;

    public bool Accept(TamingOwnerView v, double now)
    {
        var have = _view;
        if (have is not null && _state == TamingViewState.Current)
        {
            if (v.CharacterSession != have.CharacterSession || v.WorldEpoch != have.WorldEpoch) return false;
            if (v.Sequence <= have.Sequence) return false;
        }
        else if (have is not null && v.CharacterSession == have.CharacterSession && v.WorldEpoch == have.WorldEpoch && v.Sequence <= have.Sequence)
            return false;
        Volatile.Write(ref _view, v);
        _at = now;
        _state = TamingViewState.Current;
        return true;
    }

    /// <summary>The clock moved: a view of running attempts without a keepalive for 3 s goes stale (an empty view stays: the
    /// server sends none while nothing runs).</summary>
    public bool Tick(double now)
    {
        if (_state == TamingViewState.Current && _view is { Attempts.Count: > 0 } && now - _at >= StaleSeconds)
        {
            _state = TamingViewState.Stale;
            return true;
        }
        return false;
    }

    public bool Clear()
    {
        var had = _view is not null || _state != TamingViewState.Disconnected;
        Volatile.Write(ref _view, null);
        _state = TamingViewState.Disconnected;
        _at = double.NegativeInfinity;
        return had;
    }
}

/// <summary>The server's side: each owner in game gets their own attempts' snapshot, at most 5 times a second while it
/// changes and once a second as a keepalive while attempts run, and one empty snapshot when their last one is gone.</summary>
internal sealed class TamingViewPublisher
{
    public const double MinInterval = 0.2, Keepalive = 1.0;

    private sealed class Link
    {
        public ulong Join;        // the owner's session this token belongs to
        public ulong Token;
        public ulong Sequence;
        public double LastSent = double.NegativeInfinity;
        public byte[]? LastBody;  // what was sent last, without the header (a change makes it due)
        public bool Empty;        // the last one sent was empty: nothing more until an attempt
    }

    private readonly Dictionary<PlayerRef, Link> _links = [];

    internal int Links => _links.Count;

    /// <summary>Tests: a fixed token source.</summary>
    internal Func<ulong> NewToken { get; set; } = () =>
    {
        Span<byte> b = stackalloc byte[8];
        ulong t;
        do
        {
            RandomNumberGenerator.Fill(b);
            t = BitConverter.ToUInt64(b);
        } while (t == 0);
        return t;
    };

    /// <summary>One step: every owner in game (<paramref name="online"/>, by their session entity, with their session)
    /// whose view is due gets it through <paramref name="send"/> (false: not sent, tried again later). An owner whose game
    /// cannot take a view (<paramref name="reachable"/> false: a game without Kiln or without the channel, a lab bot) gets
    /// none built.</summary>
    public void Step(IReadOnlyList<(PlayerRef Owner, ulong Session)> online, Func<PlayerRef, IReadOnlyList<TamingAttemptView>> attemptsOf, ulong epoch, double now,
        Func<PlayerRef, byte[], bool> send, Func<PlayerRef, bool>? reachable = null, Func<PlayerRef, byte>? protocolOf = null)
    {
        var seen = new HashSet<PlayerRef>();
        foreach (var (owner, session) in online)
        {
            var key = owner with { Entity = EntityRef.None };
            seen.Add(key);
            if (reachable is not null && !reachable(owner)) continue;
            var attempts = attemptsOf(owner);
            _links.TryGetValue(key, out var l);
            if (attempts.Count == 0 && (l is null || l.Empty)) continue;   // nothing runs and nothing to clear
            if (l is null || l.Join != session) _links[key] = l = new Link { Join = session, Token = NewToken() };
            var list = attempts.Take(TamingViewCodec.MaxAttempts).Select(a => a.Spent.Count > TamingViewCodec.MaxSpent ? a with { Spent = a.Spent.Take(TamingViewCodec.MaxSpent).ToArray() } : a).ToList();
            // the view the owner's game reads (kiln:taming v2 only to a game whose hello says so: a v1 reader refuses it)
            var protocol = protocolOf?.Invoke(owner) ?? TamingViewCodec.Protocol1;
            byte[] body;
            try { body = TamingViewCodec.Write(new TamingOwnerView(epoch, l.Token, 0, list), protocol); }
            catch (ArgumentException e)
            {
                TamingViewLog.Warn($"Kiln.Taming: the taming view of {owner} was not sent: {e.Message}");
                l.LastSent = now;
                continue;
            }
            var changed = l.LastBody is null || !body.AsSpan(25).SequenceEqual(l.LastBody);   // past the header (protocol, epoch, session, sequence)
            var due = changed ? now - l.LastSent >= MinInterval : list.Count > 0 && now - l.LastSent >= Keepalive;
            if (!due) continue;
            var view = new TamingOwnerView(epoch, l.Token, l.Sequence + 1, list);
            var bytes = TamingViewCodec.Write(view, protocol);
            l.LastSent = now;
            if (!send(owner, bytes)) continue;
            l.Sequence++;
            l.LastBody = body.AsSpan(25).ToArray();
            l.Empty = list.Count == 0;
        }
        foreach (var gone in _links.Keys.Where(k => !seen.Contains(k)).ToList()) _links.Remove(gone);
    }
}

internal static class TamingViewLog
{
    internal static Action<string> Warn = m => Backend.Current.Log(0, LogLevel.Warn, m);
}

/// <summary>
/// This game's view of its own taming attempts, as the server sends it on the channel kiln:taming (each owner gets their own
/// attempts only): their state, step, revision and challenge, the time left and the costs spent, for a mod's own taming UI.
/// A view is informational: a request built from it is checked again on the server. A vanilla server, or one without
/// Kiln.Taming, sends nothing. Since 0.2.0-dev.32.
/// </summary>
[ClientOnly]
public static class TamingClient
{
    /// <summary>The capability: this game reads its own taming view.</summary>
    public const string Capability = "taming.progress.client";

    /// <summary>The server's capability: <c>"taming.progress.server"</c>, on where a server world runs with Kiln.Network and
    /// sends each owner the view of their attempts (channel <c>kiln:taming</c>). Since 0.2.0-dev.32.</summary>
    public const string ServerCapability = "taming.progress.server";

    private static readonly TamingViewCache Cache = new();
    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    private static NetChannel? _channel;
    private static TamingViewState _posted = TamingViewState.Disconnected;
    private static readonly object Gate = new();

    /// <summary>The latest view, or null (none yet, disconnected). One immutable snapshot: read it once per frame.</summary>
    [AnyThread]
    public static TamingOwnerView? Snapshot => Cache.View;

    /// <summary>Whether <see cref="Snapshot"/> is current, stale or there is none.</summary>
    [AnyThread]
    public static TamingViewState State
    {
        get
        {
            lock (Gate)
            {
                Cache.Tick(Now);
                return Cache.State;
            }
        }
    }

    private static double Now => Clock.Elapsed.TotalSeconds;

    internal static NetChannel? Channel => _channel;

    /// <summary>Opens the channel (a game client: its view; a server: the publisher's side).</summary>
    internal static void Start()
    {
        lock (Gate)
        {
            if (_channel is not null || !Network.Available) return;
            try
            {
                _channel = Network.Channel("kiln:taming", "1", required: false, maxMessageBytes: TamingViewCodec.MaxBytes);
                _channel.OnRaw(OnRaw);
                // the newest view this game reads (v2: the target's name): a server sends v2 only to a game that says so
                Network.SetHandshakeProperty(TamingViewCodec.ViewProperty, static () => "2");
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException)
            {
                TamingViewLog.Warn($"Kiln.Taming: the channel kiln:taming did not open: {e.Message}");
            }
        }
    }

    private static void OnRaw(NetContext ctx, ushort id, ReadOnlySpan<byte> body)
    {
        if (id != TamingViewCodec.ViewMessage || !ctx.Sender.IsServer) return;   // a view comes from the server only
        var view = TamingViewCodec.Read(body, out var error);
        if (view is null)
        {
            Backend.Current.Log(0, LogLevel.Debug, $"Kiln.Taming: a taming view was refused: {error}");
            return;
        }
        Receive(view);
    }

    internal static bool Receive(TamingOwnerView view)
    {
        bool taken;
        lock (Gate) taken = Cache.Accept(view, Now);
        if (!taken) return false;
        Events.Enqueue(new TamingOwnerViewChangedEvent(view));
        PostState();
        return true;
    }

    internal static void Disconnected()
    {
        bool had;
        lock (Gate) had = Cache.Clear();
        if (had) PostState();
    }

    private static void PostState()
    {
        var now = State;
        if (now == _posted) return;
        _posted = now;
        Events.Enqueue(new TamingViewStateChangedEvent(now));
    }

    internal static void ResetForTests()
    {
        lock (Gate) Cache.Clear();
        _posted = TamingViewState.Disconnected;
    }
}

/// <summary>This game got a new view of its own taming attempts. Client main thread. Since 0.2.0-dev.32.</summary>
[ClientOnly]
public sealed class TamingOwnerViewChangedEvent : KilnEvent
{
    internal TamingOwnerViewChangedEvent(TamingOwnerView view) => View = view;
    /// <summary>The new view.</summary>
    public TamingOwnerView View { get; }
}

/// <summary>This game's taming view went current, stale or away. Client main thread. Since 0.2.0-dev.32.</summary>
[ClientOnly]
public sealed class TamingViewStateChangedEvent : KilnEvent
{
    internal TamingViewStateChangedEvent(TamingViewState state) => State = state;
    /// <summary>The state now.</summary>
    public TamingViewState State { get; }
}

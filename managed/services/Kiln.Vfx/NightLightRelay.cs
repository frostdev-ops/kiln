// SPDX-License-Identifier: MIT
// The night light's holds and their way to the screen.
//
// Server: NightLight keeps its holds here (any thread). The service tick sends each Kiln client what is in force for its player, when
// that changes, over the channel "kiln:nightlight" v1 (required: false, so it never blocks a join; a player without Kiln has no
// channel and sees the game's night). A message carries the values, so a client needs Kiln and not the mod.
//
// Client: what is drawn is the newest client mod's hold, else the server's: a hosting client reads its own server's holds, a joined
// client what its server last sent (dropped when the connection goes). It goes to kiln.nightlight when it changes, from the call that
// changed it and from the client world's tick.
using System.Reflection;

namespace Kiln;

internal static unsafe class NightLightRelay
{
    public const string ChannelName = "kiln:nightlight";
    public const string ChannelVersion = "1";
    private const ushort MsgSet = 1;
    private const int LookSteps = 30;   // server: how often new players are looked for
    private const int RetrySteps = 30;  // client: how often hooks that could not be placed yet are tried again

    /// <summary>One night on the wire. Held false: the game's own (the numbers but <paramref name="Fade"/> say nothing).
    /// EyeLimit 0: Kiln's default.</summary>
    internal sealed record SetMsg(bool Held, float Moon, float Sky, float Ambient, float FogGlow, float EyeLimit, float Fade, string Id, string Name)
    {
        /// <summary>The same night from the same mod; the fade is only the way there.</summary>
        public bool SameNight(SetMsg o) => this with { Fade = 0 } == o with { Fade = 0 };
    }

    private static readonly object Lock = new();        // the books, what clients were told, what was received
    private static readonly object ApplyLock = new();   // the one value given to kiln.nightlight
    private static readonly NightLightHolds Server = new();
    private static readonly NightLightHolds Local = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<NetPeer, (SetMsg Night, long Order)> Told = new(ReferenceEqualityComparer.Instance);  // the hold, with its own fade
    private static NetChannel? _channel;
    private static SetMsg? _received;
    private static volatile bool _left;     // a host's client world is over: its server's, which may run on for a moment, is not drawn
    private static float _fade;             // seconds, of the last change to what is drawn here
    private static volatile bool _changed;  // server: send at the next tick
    private static IDisposable? _sweep, _playerLeft;
    private static bool _listening, _ticking;
    private static SetMsg? _applied;        // null: the game's night
    private static bool _given, _retry;
    private static int _warnedBright, _warnedRemote;

    /// <summary>Whether this is a hosting client, and its player. Tests set it.</summary>
    internal static Func<(bool Hosting, EntityId Me)> LocalState = DefaultLocalState;

    /// <summary>Whether this game joined a server hosted elsewhere. Tests set it.</summary>
    internal static Func<bool> Joined = static () => Client.IsRemote;

    private static (bool, EntityId) DefaultLocalState() => Client.IsHosting ? (true, Client.LocalPlayer) : (false, EntityId.None);

    public static bool Open => _channel is not null;

    /// <summary>Opens the channel (Kiln's own, not the calling mod's). Idempotent; fails soft without kiln.net.</summary>
    public static void Start()
    {
        lock (Lock)
        {
            if (_channel is not null || !Network.Available) return;
            AsKiln(static () =>
            {
                try
                {
                    _channel = Network.Channel(ChannelName, ChannelVersion, required: false)
                        .Register<SetMsg>(MsgSet, static (m, w) => Write(w, m), static (ref NetReader r) => Read(ref r), static (m, _) => OnSet(m),
                            NetDirection.ToClient);
                    _sweep ??= ServiceTick.Add("kiln night light", static (in TickInfo t) => Sweep(t.Step));
                    if (!_listening)
                    {
                        Network.Disconnected += static peer => { if (peer.IsServer) Forget(); };
                        _listening = true;
                    }
                }
                catch (Exception e)
                {
                    NightLightLog.Warn($"relay channel {ChannelName} unavailable: {e.Message}");
                }
            });
        }
    }

    private static void Write(NetWriter w, SetMsg m) =>
        w.Bool(m.Held).Single(m.Moon).Single(m.Sky).Single(m.Ambient).Single(m.FogGlow).Single(m.EyeLimit).Single(m.Fade).String(m.Id).String(m.Name);

    private static SetMsg Read(ref NetReader r) =>
        new(r.Bool(), r.Single(), r.Single(), r.Single(), r.Single(), r.Single(), r.Single(), r.String(), r.String());

    private static SetMsg Message(NightLightHolds.Hold h) =>
        new(true, h.Options.Moon, h.Options.Sky, h.Options.Ambient, h.Options.FogGlow, h.Options.EyeLimit ?? 0, Seconds(h.Options.Fade), h.Id, h.Name);

    private static float Seconds(TimeSpan t) => (float)Math.Clamp(t.TotalSeconds, 0, 3600);

    // ---- the calls of mods (any thread) ----
    // api and calling: the public member and the code that called it. Off the mod's callbacks (its own thread, a timer) the call is
    // still that mod's, and a mod that has unloaded holds and releases nothing (docs/kiln/services/README.md, "Late calls").

    private static void Check(NightLightOptions o)
    {
        ArgumentNullException.ThrowIfNull(o, "options");
        foreach (var (value, name) in ((float, string)[])[(o.Moon, "Moon"), (o.Sky, "Sky"), (o.Ambient, "Ambient"), (o.FogGlow, "FogGlow")])
        {
            if (!float.IsFinite(value) || value < 0) throw new ArgumentOutOfRangeException("options", value, $"{name} is 0 or more (1 = the game's night)");
            if (value > 1 && Interlocked.Exchange(ref _warnedBright, 1) == 0)
                NightLightLog.Warn($"{name} {value} is above 1: a brighter night than the game's; its automatic exposure may take much of that back");
        }
        if (o.EyeLimit is { } limit && !(float.IsFinite(limit) && limit > 0))
            throw new ArgumentOutOfRangeException("options", limit, "EyeLimit is an exposure above 0, or null for Kiln's default");
        if (o.Fade < TimeSpan.Zero) throw new ArgumentOutOfRangeException("options", o.Fade, "Fade is 0 or more");
    }

    public static void HoldServer(EntityId player, NightLightOptions options, string api, Assembly calling)
    {
        Check(options);
        if (!Owner(api, calling, out var owner)) return;
        Start();
        lock (Lock)
        {
            Server.Set(owner, player, options);
            _fade = Seconds(options.Fade);
            _changed = true;
        }
        if (Joined() && Interlocked.Exchange(ref _warnedRemote, 1) == 0)
            NightLightLog.Warn($"{owner?.Info.Id ?? "a mod"} holds NightLight in a game that joined a server: NightLight is the server side's " +
                               "and changes nothing here (ClientNightLight darkens this screen)");
        if (!player.IsNone) WatchPlayers();
        Changed();
    }

    public static void ReleaseServer(EntityId player, string api, Assembly calling)
    {
        if (!ModContext.TryCallerOrRetired(api, calling, out var owner)) return;
        lock (Lock)
        {
            if (Server.Release(owner, player) is not { } gone) return;
            _fade = Seconds(gone.Options.Fade);
            _changed = true;
        }
        Changed();
    }

    public static void HoldLocal(NightLightOptions options, string api, Assembly calling)
    {
        Check(options);
        if (!Owner(api, calling, out var owner)) return;
        lock (Lock)
        {
            Local.Set(owner, EntityId.None, options);
            _fade = Seconds(options.Fade);
        }
        Changed();
    }

    public static void ReleaseLocal(string api, Assembly calling)
    {
        if (!ModContext.TryCallerOrRetired(api, calling, out var owner)) return;
        lock (Lock)
        {
            if (Local.Release(owner, EntityId.None) is not { } gone) return;
            _fade = Seconds(gone.Options.Fade);
        }
        Changed();
    }

    public static NightLightState ServerState(EntityId player, string api, Assembly calling)
    {
        var known = ModContext.TryCallerOrRetired(api, calling, out var owner, kind: LateCallKind.StillReads);
        lock (Lock)
        {
            var state = State(Server.Winner(player) is { } h ? Message(h) : null, fromServer: true);
            return known ? state with { OwnHold = Server.Own(owner, player)?.Options } : state;
        }
    }

    public static NightLightState LocalScreenState(string api, Assembly calling)
    {
        var known = ModContext.TryCallerOrRetired(api, calling, out var owner, kind: LateCallKind.StillReads);
        var (value, fromServer) = InForce();
        lock (Lock)
        {
            var state = State(value, fromServer);
            return known ? state with { OwnHold = Local.Own(owner, EntityId.None)?.Options } : state;
        }
    }

    private static NightLightState State(SetMsg? m, bool fromServer) => m is null
        ? new NightLightState()
        : new NightLightState
        {
            Held = true, Moon = m.Moon, Sky = m.Sky, Ambient = m.Ambient, FogGlow = m.FogGlow, EyeLimit = m.EyeLimit > 0 ? m.EyeLimit : null,
            HeldBy = m.Id, DisplayName = m.Name.Length > 0 ? m.Name : "Kiln", FromServer = fromServer,
        };

    /// <summary>The calling mod (null: Kiln's own), watched so that its holds end when it unloads. False for a mod that has
    /// unloaded (logged once): nothing would end a hold of it.</summary>
    private static bool Owner(string api, Assembly calling, out ModContext? owner)
    {
        if (!ModContext.TryCaller(api, calling, out owner)) return false;
        if (owner is not { } mod) return true;
        lock (Lock)
        {
            if (Watched.Contains(mod)) return true;
            if (mod.TryOnRetiring(() => Retire(mod))) return Watched.Add(mod);
        }
        ModContext.LateCall(api, mod);  // it went meanwhile
        owner = null;
        return false;
    }

    internal static void Retire(ModContext mod)
    {
        lock (Lock)
        {
            Watched.Remove(mod);
            var server = Server.RemoveOwner(mod);
            var local = Local.RemoveOwner(mod);
            if (server is null && local is null) return;
            _fade = Seconds((local ?? server)!.Options.Fade);  // on this screen its own hold went before the server's
            _changed |= server is not null;
        }
        Apply();
        // the mod that leaves may have been the one whose tick carried the service tick: tell the players now where that can be done
        if (_changed && Game.IsTickThread) Sweep(0);
    }

    private static void WatchPlayers()
    {
        lock (Lock)
        {
            if (_playerLeft is not null) return;
            AsKiln(static () =>
            {
                try
                {
                    _playerLeft = Events.On<PlayerLeftEvent>(static e => PlayerLeft(e.Player.Entity));
                }
                catch (Exception e)
                {
                    NightLightLog.Warn($"players who leave keep their holds until the mod releases them: {e.Message}");
                }
            });
        }
    }

    internal static void PlayerLeft(EntityId player)
    {
        lock (Lock)
        {
            if (Server.RemovePlayer(player) is null) return;
            _changed = true;
        }
        Apply();
    }

    private static void Changed()
    {
        EnsureClientTick();
        Apply();
    }

    // ---- server: the service tick ----

    internal static void Sweep(ulong step)
    {
        if (!_changed && step % LookSteps != 0) return;
        _changed = false;
        if (_channel is not { } channel) return;
        lock (Lock)
            if (Server.Count == 0 && Told.Count == 0) return;
        try
        {
            Tell(Network.Peers.Where(static p => !p.IsServer && p.State == NetPeerState.Ready && p.HasChannel(ChannelName)).ToList(),
                (peer, message) => channel.SendTo(peer, message));
        }
        catch (Exception e)
        {
            NightLightLog.Warn($"could not send the night to the players: {e.Message}");
        }
    }

    /// <summary>Sends every peer what is in force for its player, where that differs from what it was told.</summary>
    internal static void Tell(IReadOnlyList<NetPeer> peers, Func<NetPeer, SetMsg, bool> send)
    {
        List<(NetPeer Peer, SetMsg Message, (SetMsg Night, long Order) Now)> due = [];
        lock (Lock)
        {
            foreach (var gone in Told.Keys.Where(k => !peers.Contains(k)).ToList()) Told.Remove(gone);
            foreach (var peer in peers)
            {
                var known = Told.TryGetValue(peer, out var told);
                if (Server.Winner(peer.Player) is not { } h)
                {
                    if (known) due.Add((peer, new SetMsg(false, 1, 1, 1, 1, 0, told.Night.Fade, "", ""), default));
                    continue;
                }
                var now = (Night: Message(h), h.Order);
                if (known && now.Night.SameNight(told.Night) && now.Night.Fade >= told.Night.Fade)
                {
                    Told[peer] = now;  // nothing to say, but this is the hold that ends one day
                    continue;
                }
                // an older hold is back because the newer one ended: over the ended one's fade, as on a host's own screen
                due.Add((peer, known && h.Order < told.Order ? now.Night with { Fade = told.Night.Fade } : now.Night, now));
            }
        }
        foreach (var (peer, message, now) in due)
        {
            if (!send(peer, message)) continue;  // looked at again with the next new players
            lock (Lock)
            {
                if (message.Held) Told[peer] = now;
                else Told.Remove(peer);
            }
        }
    }

    // ---- client ----

    internal static void OnSet(SetMsg m)
    {
        // a hosting client is a peer of its own server too, and reads the holds themselves
        if (LocalState().Hosting) return;
        if (m.Held && !(Fine(m.Moon) && Fine(m.Sky) && Fine(m.Ambient) && Fine(m.FogGlow) && Fine(m.EyeLimit) && Fine(m.Fade)))
        {
            NightLightLog.Warn("the server sent a night with a value that is no strength: ignored");
            return;
        }
        lock (Lock)
        {
            _received = m.Held ? m : null;
            _fade = Fine(m.Fade) ? Math.Min(m.Fade, 3600) : 0;
        }
        Changed();

        static bool Fine(float v) => float.IsFinite(v) && v >= 0;
    }

    /// <summary>The connection to the server is gone: so is what it held, at once. Also a host's own, whose client world ends before
    /// its server's (Client.IsHosting is still true here) and whose main menu steps no client world to look again.</summary>
    internal static void Forget()
    {
        _left = LocalState().Hosting;
        lock (Lock)
        {
            _received = null;
            _fade = 0;
        }
        Apply();
    }

    /// <summary>What is drawn here: a client mod's hold, else the server's.</summary>
    internal static (SetMsg? Value, bool FromServer) InForce()
    {
        var (hosting, me) = LocalState();
        lock (Lock)
        {
            if (Local.Winner(EntityId.None) is { } own) return (Message(own), false);
            if (hosting) return !_left && Server.Winner(me) is { } h ? (Message(h), true) : (null, false);
            return _received is { } r ? (r, true) : (null, false);
        }
    }

    /// <summary>Gives kiln.nightlight what is in force, when it changed. Nothing before the first hold.</summary>
    internal static void Apply(bool retryNow = false)
    {
        var table = NightLightNative.T;
        if (table == null) return;
        lock (ApplyLock)
        {
            var (want, _) = InForce();
            if (want is null && !_given) return;
            var same = want is null ? _applied is null : _applied is not null && want.SameNight(_applied);
            var quicker = same && want is not null && want.Fade < _applied!.Fade;  // kiln.nightlight ignores it once it is there
            if (_given && same && !quicker && !(_retry && retryNow)) return;
            float fade;
            lock (Lock) fade = _fade;
            int result;
            if (want is null)
            {
                result = table->Set(null, fade);
            }
            else
            {
                var values = new NightLightNative.Values
                {
                    Size = (uint)sizeof(NightLightNative.Values), Moon = want.Moon, Sky = want.Sky, Ambient = want.Ambient, FogGlow = want.FogGlow,
                    EyeLimit = want.EyeLimit,
                };
                result = table->Set(&values, fade);
            }
            _applied = want;
            _given = true;
            // the hooks may not be placeable yet (the game's code is not checkable): the same night again, later
            _retry = want is not null && result == NightLightNative.Ok && NightLightNative.Read(out var s) && s.Hooked == 0;
            if (result != NightLightNative.Ok) NightLightLog.Debug($"kiln.nightlight did not take the night ({result}): {ClientNightLight.Reason}");
        }
    }

    /// <summary>A step of the client world: there is one, so a host's server is drawn again.</summary>
    internal static void ClientStep(ulong step)
    {
        _left = false;
        Apply(retryNow: step % RetrySteps == 0);
    }

    private static void EnsureClientTick()
    {
        lock (Lock)
        {
            if (_ticking) return;
            AsKiln(static () =>
            {
                Client.Tick += static (in TickInfo t) => ClientStep(t.Step);
                _ticking = true;
            });
        }
    }

    private static void AsKiln(Action work)
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            work();
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    /// <summary>Tests only.</summary>
    internal static void ResetForTests()
    {
        lock (Lock)
        {
            Server.Clear();
            Local.Clear();
            Watched.Clear();
            Told.Clear();
            _playerLeft?.Dispose();  // the channel is the process's: it stays open
            (_received, _playerLeft, _applied) = (null, null, null);
            (_fade, _changed, _given, _retry, _left) = (0, false, false, false, false);
            (_warnedBright, _warnedRemote) = (0, 0);
            LocalState = DefaultLocalState;
            Joined = static () => Client.IsRemote;
        }
    }
}

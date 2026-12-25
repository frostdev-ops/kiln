// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Kiln;

// What a server holds on a player inside the game's own step (playerState holds with cadence INLINE: stamina, mana,
// velocity, the outside-world countdown, pending fall damage, root motion scale) goes to that player's game, which applies
// the same, so what it predicts agrees with the server. A game without this channel (Kiln 33.x, no Kiln) gets nothing: the
// server holds it there all the same. Each message is everything held on that player; the newest revision counts; it is
// repeated while something is held, and forgotten when the repeats stop.
internal static unsafe class PlayerStepProjection
{
    private const string Channel = "kiln:player-step";
    internal const int Slots = 16;  // fields a message carries (players/step_holds_link.h)
    internal const int SnapshotBytes = 16 + Slots * 8;
    internal const int PaddingBytes = 3;  // the most zero bytes the game's transport adds after a message
    internal const int ResendMs = 1000;
    internal const int ExpireMs = 4000;
    internal const int Clears = 3;  // how often "nothing is held" is sent
    private const uint Known = (1u << Slots) - 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Link
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint> ServerAny;
        public delegate* unmanaged[Cdecl]<uint, float*, uint> ServerRanges;
        public delegate* unmanaged[Cdecl]<uint, uint, float*, void> ClientSet;
        public delegate* unmanaged[Cdecl]<void> ClientClear;
    }

    // LoHi: the least and most of each field, 2 numbers a slot; an open end is infinite
    internal readonly record struct Snapshot(uint Entity, uint Mask, ulong Revision, float[] LoHi)
    {
        internal void Encode(NetWriter w)
        {
            w.UInt32(Entity).UInt32(Mask).UInt64(Revision);
            foreach (var v in LoHi) w.Single(v);
        }

        internal static Snapshot Decode(ref NetReader r)
        {
            var entity = r.UInt32();
            var mask = r.UInt32();
            var revision = r.UInt64();
            var values = new float[Slots * 2];
            for (var i = 0; i < values.Length; i++) values[i] = r.Single();
            var bad = entity is < 1 or > 64 || revision == 0 || (mask & ~Known) != 0 || r.Remaining > PaddingBytes ||
                r.Rest().IndexOfAnyExcept((byte)0) >= 0;
            for (var i = 0; i < Slots; i++)
            {
                var (low, high) = (values[2 * i], values[2 * i + 1]);
                bad |= float.IsNaN(low) || float.IsNaN(high);
                // what is held becomes the game's own value: only an open end may be infinite
                if ((mask & (1u << i)) != 0) bad |= low > high || float.IsPositiveInfinity(low) || float.IsNegativeInfinity(high);
            }
            if (bad) throw new NetFormatException("invalid player step hold snapshot");
            return new(entity, mask, revision, values);
        }
    }

    // what one player's game was last told
    internal sealed class PeerState
    {
        private readonly float[] _values = new float[Slots * 2];
        private uint _entity, _mask;
        private ulong _revision;
        private long _sentAt;
        private int _clearsLeft;
        private bool _unsent;  // the newest change has not gone out: due at once, not at the next repeat

        // The state now. A message to send, or null: nothing is due. done: the player's game knows there is nothing held.
        internal Snapshot? Next(uint entity, uint mask, ReadOnlySpan<float> values, long now, ref ulong revisions)
        {
            if (entity != _entity || mask != _mask || !values.SequenceEqual(_values) || _revision == 0)
            {
                _entity = entity;
                _mask = mask;
                values.CopyTo(_values);
                _revision = ++revisions;
                _clearsLeft = mask == 0 ? Clears : 0;
                _unsent = true;
            }
            else if (!_unsent && now - _sentAt < ResendMs) return null;
            return new(_entity, _mask, _revision, (float[])_values.Clone());
        }

        internal void Sent(long now, out bool done)
        {
            _sentAt = now;
            _unsent = false;
            done = _mask == 0 && --_clearsLeft <= 0;
        }
    }

    private static Link* _link;
    private static NetChannel? _channel;

    // server tick state: the players whose game has been told something
    private static readonly Dictionary<NetPeer, PeerState> Told = new(ReferenceEqualityComparer.Instance);
    private static ulong _revisions;

    // client main thread state
    private static NetPeer? _server;
    private static ulong _newest;
    private static long _seenAt;

    internal static void Start()
    {
        var link = Services.Get<Link>("kiln.internal.player_step_link", 1);
        if (link == null || link->ServerAny == null || link->ServerRanges == null || link->ClientSet == null || link->ClientClear == null)
            return;
        using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a (gone) mod's late call
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            _link = link;
            _channel = Network.Channel(Channel, "1", required: false, maxMessageBytes: SnapshotBytes + PaddingBytes)
                .Register<Snapshot>(0, static (s, w) => s.Encode(w), Snapshot.Decode, Receive, NetDirection.ToClient);
            Network.Disconnected += peer =>
            {
                if (ReferenceEquals(_server, peer)) ClearClient();
            };
            Events.On<NetPeerLeftEvent>(e => Told.Remove(e.Peer));
        }
        catch (Exception e)
        {
            _channel = null;
            Backend.Current.Log(0, LogLevel.Warn, $"player step hold projection is unavailable: {e.Message}");
        }
        finally { ModContext.CurrentMod = previous; }
    }

    internal static void PumpServer()
    {
        var t = _link;
        var channel = _channel;
        if (t == null || channel is null) return;
        var any = t->ServerAny() != 0;
        if (!any && Told.Count == 0) return;  // every server step: nothing held costs one call and allocates nothing
        var now = Environment.TickCount64;
        var peers = NetEngine.ServerPeers();
        foreach (var gone in Told.Keys.Where(p => !peers.Contains(p)).ToArray()) Told.Remove(gone);
        var values = stackalloc float[Slots * 2];
        foreach (var peer in peers)
        {
            if (peer.IsLab || peer.State != NetPeerState.Ready || !peer.HasChannel(Channel) || peer.Player.IsNone ||
                Players.Find(peer.Player) is not { InGame: true } player)
                continue;
            var entity = player.Entity.Value;
            new Span<float>(values, Slots * 2).Clear();
            var mask = any ? t->ServerRanges(entity, values) : 0;
            if (!Told.TryGetValue(peer, out var state))
            {
                if (mask == 0) continue;
                Told[peer] = state = new PeerState();
            }
            if (state.Next(entity, mask, new ReadOnlySpan<float>(values, Slots * 2), now, ref _revisions) is not { } message ||
                !channel.SendTo(peer, message))
                continue;
            state.Sent(now, out var done);
            if (done) Told.Remove(peer);
        }
    }

    private static void Receive(Snapshot snapshot, NetContext ctx)
    {
        if (_link == null || !ctx.Sender.IsServer || !ReferenceEquals(ctx.Sender, NetEngine.ServerLink)) return;
        if (!ReferenceEquals(_server, ctx.Sender))
        {
            ClearClient();
            _server = ctx.Sender;
        }
        if (snapshot.Revision < _newest) return;
        _newest = snapshot.Revision;
        _seenAt = Environment.TickCount64;
        fixed (float* values = snapshot.LoHi) _link->ClientSet(snapshot.Entity, snapshot.Mask, values);
    }

    internal static void PumpClient()
    {
        if (_server is null) return;
        if (!ReferenceEquals(_server, NetEngine.ServerLink) || Environment.TickCount64 - _seenAt > ExpireMs) ClearClient();
    }

    private static void ClearClient()
    {
        if (_server != null && _link != null) _link->ClientClear();
        _server = null;
        _newest = 0;
    }
}

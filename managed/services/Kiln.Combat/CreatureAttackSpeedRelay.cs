// SPDX-License-Identifier: MIT
// Creature attack speed on joined clients (since 1.0), on kiln:speed (ActionSpeedRelay's channel): message 8. Every step
// while a creature has a rate, the server reads the attack starts its authority plays at one (kiln.combat.speed's
// creature_instances: creature, sequence id, trigger time, rate) and tells each Kiln client the new and changed ones; a
// start whose creature a mod gave its normal speed back is told at 1. A start that ends is not told: a client runs behind
// the server and may still be playing its end. The client keeps each creature's last two starts and hands them to
// kiln.combat.speed (set_remote_creature_instances), which plays exactly those at the named rate. The trigger time is the
// server's simulation time at the start and replicates with the sequence, so nothing has to prove which body a client's
// copy is: another body that takes the id never has the same key. A creature the server has not named for KeepMs goes from
// the list, so that a client pays for scaled attacks only while there are some. A client of an older Kiln drops message 8 (kiln.net
// ignores unknown ids); a server of an older Kiln sends none; a server with no rate set reads and sends nothing.
namespace Kiln;

internal static unsafe class CreatureAttackSpeedRelay
{
    public const ushort MsgAttacks = 8;
    internal const int RowsPerMessage = 512;
    /// <summary>Creatures a client keeps starts of; two starts each fill the native list.</summary>
    internal const int MaxCreatures = CreatureSpeedNative.MaxInstances / 2;
    /// <summary>How long a client keeps a creature's starts after the last one was named: far beyond any attack's length.</summary>
    internal const long KeepMs = 5 * 60_000;

    /// <summary>One start of an attack and the rate it plays at (1: its normal speed again).</summary>
    internal readonly record struct Row(uint Entity, uint Sequence, long Trigger, float Rate);

    internal sealed record AttacksMsg(byte Version, Row[] Rows);

    private static readonly object Lock = new();
    // server (tick thread): the starts the clients were told, with the rate told, and the world session they belong to
    private static readonly Dictionary<(uint, uint, long), float> Told = new();
    private static long _session = -1;
    // client: per creature its last two starts, and when the creature was last named (the oldest goes first)
    private static readonly Dictionary<uint, (long Order, long At, Row Newest, Row Before)> Kept = new();
    private static long _order, _nextSweep;
    private static bool _unpushed;

    // ---- seams (tests) ----
    internal static Func<AttacksMsg, bool>? SendHook;
    internal static Func<Row[]> Poll = Read;
    internal static Func<long> Clock = static () => Environment.TickCount64;

    // ---- the wire ----

    internal static void Encode(NetWriter w, AttacksMsg m)
    {
        w.Byte(m.Version).UInt16((ushort)m.Rows.Length);
        foreach (var r in m.Rows) w.UInt32(r.Entity).UInt32(r.Sequence).Int64(r.Trigger).Single(r.Rate);
    }

    internal static AttacksMsg Decode(ref NetReader r)
    {
        var version = r.Byte();
        if (version != ActionSpeedRelay.WireVersion)
            throw new NetFormatException($"{ActionSpeedRelay.ChannelName}: creature attacks version {version}, this Kiln reads {ActionSpeedRelay.WireVersion}");
        int n = r.UInt16();
        if (n > RowsPerMessage)
            throw new NetFormatException($"{ActionSpeedRelay.ChannelName}: {n} creature attacks (at most {RowsPerMessage})");
        var rows = new Row[n];
        for (var i = 0; i < n; i++) rows[i] = new Row(r.UInt32(), r.UInt32(), r.Int64(), r.Single());
        return new AttacksMsg(version, rows);
    }

    // ---- every step (ActionSpeedRelay's sweep, tick thread) ----

    internal static void Tick()
    {
        lock (Lock)
        {
            if (Kept.Count > 0 && Clock() is var now && now >= _nextSweep)
            {
                _nextSweep = now + KeepMs / 10;
                foreach (var (creature, kept) in Kept)
                    if (now - kept.At >= KeepMs)
                    {
                        Kept.Remove(creature);
                        _unpushed = true;
                    }
            }
            if (_unpushed) Push();
        }
        if (!CreatureAttackSpeedState.IsJoinedClient()) ServerTick();
    }

    private static void ServerTick()
    {
        var session = CreatureAttackSpeedState.Session();
        if (session != _session)
        {
            _session = session;
            Told.Clear();
        }
        var rated = CreatureAttackSpeedState.Applied;
        if (rated.Count == 0 && Told.Count == 0) return;  // no mod's value: nothing to read, nothing to send
        foreach (var rows in Changes(rated.Count > 0 ? Poll() : [], rated).Chunk(RowsPerMessage))
            Send(new AttacksMsg(ActionSpeedRelay.WireVersion, rows));
    }

    /// <summary>What the clients have to hear: the starts played now that are new or at another rate, and at 1 the told
    /// starts of a creature that has no rate any more.</summary>
    internal static List<Row> Changes(IReadOnlyList<Row> now, IReadOnlyDictionary<uint, (uint Incarnation, double Rate)> rated)
    {
        var rows = new List<Row>();
        var playing = new HashSet<(uint, uint, long)>();
        foreach (var r in now)
        {
            var key = (r.Entity, r.Sequence, r.Trigger);
            playing.Add(key);
            if (Told.TryGetValue(key, out var was) && was == r.Rate) continue;
            Told[key] = r.Rate;
            rows.Add(r);
        }
        foreach (var key in Told.Keys.Where(k => !playing.Contains(k)).ToArray())
        {
            if (!rated.ContainsKey(key.Item1)) rows.Add(new Row(key.Item1, key.Item2, key.Item3, 1));
            Told.Remove(key);
        }
        return rows;
    }

    private static Row[] Read()
    {
        var m = CreatureSpeedNative.M;
        if (m == null || m->CreatureInstances == null) return [];
        uint n = 0;
        if (m->CreatureInstances(null, 0, &n) != CreatureSpeedNative.Ok || n == 0) return [];
        var buf = new CreatureSpeedNative.Instance[Math.Min(n, (uint)CreatureSpeedNative.MaxInstances)];
        fixed (CreatureSpeedNative.Instance* p = buf)
            if (m->CreatureInstances(p, (uint)buf.Length, &n) != CreatureSpeedNative.Ok) return [];
        return buf.Take((int)Math.Min(n, (uint)buf.Length)).Select(i => new Row(i.Entity, i.Sequence, i.TriggerTime, i.Rate)).ToArray();
    }

    private static void Send(AttacksMsg m)
    {
        try
        {
            if (SendHook is { } hook) hook(m);
            else ActionSpeedRelay.Channel?.SendToAll(m);
        }
        catch (Exception e)
        {
            SpeedLog.Warn($"sending creature attack speeds failed: {e.Message}");
        }
    }

    // ---- a joined client (main thread) ----

    internal static void OnMessage(AttacksMsg m)
    {
        if (ActionSpeedRelay.IsOwnCopy()) return;  // a host plays its authority's own records
        lock (Lock)
        {
            foreach (var r in m.Rows) Keep(r);
            Push();
        }
    }

    private static void Keep(Row r)
    {
        if (r.Entity == 0 || r.Sequence == 0 || new EntityId(r.Entity).IsPlayer) return;
        Kept.TryGetValue(r.Entity, out var kept);  // a missing creature: two empty starts (sequence 0)
        var (newest, before) = (kept.Newest, kept.Before);
        bool Same(Row a) => a.Sequence == r.Sequence && a.Trigger == r.Trigger;
        if (Same(before)) before = default;
        if (Same(newest)) (newest, before) = (before, default);
        if (float.IsFinite(r.Rate) && r.Rate > 0 && r.Rate != 1) (newest, before) = (r, newest);
        if (newest.Sequence == 0)
        {
            Kept.Remove(r.Entity);
            return;
        }
        Kept[r.Entity] = (++_order, Clock(), newest, before);
        if (Kept.Count > MaxCreatures) Kept.Remove(Kept.MinBy(kv => kv.Value.Order).Key);
    }

    private static void Push()
    {
        _unpushed = false;
        var m = CreatureSpeedNative.M;
        if (m == null || m->SetRemoteCreatureInstances == null) return;
        var list = Kept.Values.SelectMany(k => new[] { k.Newest, k.Before }).Where(r => r.Sequence != 0)
            .Select(r => new CreatureSpeedNative.Instance { Entity = r.Entity, Sequence = r.Sequence, TriggerTime = r.Trigger, Rate = r.Rate })
            .ToArray();
        fixed (CreatureSpeedNative.Instance* p = list)
            _unpushed = m->SetRemoteCreatureInstances(p, (uint)list.Length) == CreatureSpeedNative.ErrWrongThread;
    }

    /// <summary>A disconnect: nothing the last server named survives into the next join.</summary>
    internal static void ClearRemote()
    {
        lock (Lock)
        {
            if (Kept.Count == 0) return;
            Kept.Clear();
            Push();
        }
    }

    /// <summary>Tests: forget everything.</summary>
    internal static void Reset()
    {
        lock (Lock)
        {
            Told.Clear();
            Kept.Clear();
            _order = _nextSweep = 0;
            _session = -1;
            _unpushed = false;
        }
        SendHook = null;
        Poll = Read;
        Clock = static () => Environment.TickCount64;
    }
}

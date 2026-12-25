// SPDX-License-Identifier: MIT
// Kiln.Skills (1.0, kiln#393): cancelable pre-unlock event before a game-tree node (game's own or shadow) is unlocked,
// with the refusal reason shown to the player (Hud.Toast on Kiln clients, Chat.Tell fallback on vanilla clients).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>A player is about to unlock a node of the game's own skill tree (or a shadow node), after reachability and
/// point checks passed and before the unlock is applied. Call <see cref="CancelableEvent.Cancel"/> and set
/// <see cref="Reason"/> to refuse it; the player is shown <see cref="Reason"/> (a toast on Kiln clients, or a chat
/// message on vanilla clients) and remote clients are resynced to the server's authoritative shadow/pool state. Fires
/// on the server (or hosting client) synchronously on the game's skill-tree thread or the tick thread
/// (<see cref="AnyThreadAttribute"/>); keep handlers fast and non-blocking (avoid disk/network I/O or locks held by
/// the tick thread). Throwing handlers are isolated and logged by the event bus without crashing the unlock thread.
/// Never fires for unlearns, respecs, login migration, or forced <see cref="Progression.Unlock"/> calls. Since 1.0
/// (kiln#393).</summary>
[AnyThread]
public sealed class GameNodeUnlockingEvent : CancelableEvent
{
    internal GameNodeUnlockingEvent(EntityId player, uint nodeId, int currentLevel, int maxLevel, int cost,
        string? pool, bool isShadow)
    {
        Player = player;
        NodeId = nodeId;
        CurrentLevel = currentLevel;
        MaxLevel = maxLevel;
        Cost = cost;
        Pool = pool;
        IsShadow = isShadow;
    }

    /// <summary>The player unlocking the node.</summary>
    public EntityId Player { get; }

    /// <summary>The game-tree node id (FNV-1a of the node GUID).</summary>
    public uint NodeId { get; }

    /// <summary>The name players see for the node, never null or empty.</summary>
    public string DisplayName => DisplayNames.SkillNode(NodeId).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.SkillNode(NodeId).Source;

    /// <summary>The node's level before this unlock (0 for the first unlock).</summary>
    public int CurrentLevel { get; }

    /// <summary>The level the node would reach if allowed (<see cref="CurrentLevel"/> + 1).</summary>
    public int NextLevel => CurrentLevel + 1;

    /// <summary>Maximum levels of the node (0 for a single-unlock node, 1..7 for leveled nodes).</summary>
    public int MaxLevel { get; }

    /// <summary>The node's point cost for this unlock.</summary>
    public int Cost { get; }

    /// <summary>The named point pool paying for this node, or null when it uses the game's skill points.</summary>
    public string? Pool { get; }

    /// <summary>True when this node is stored in Kiln's shadow table rather than the game's native list.</summary>
    public bool IsShadow { get; }

    /// <summary>Reason shown to the player when canceled. Default <c>"refused"</c>.</summary>
    public string Reason { get; set; } = "refused";

    /// <summary>Summary for logs.</summary>
    public override string ToString() =>
        $"unlock 0x{NodeId:x8} ({DisplayName}) by {Player} L{CurrentLevel}->{NextLevel} (cost {Cost}" +
        (Pool is not null ? $", pool {Pool}" : "") + (Canceled ? $", canceled: {Reason}" : "") + ")";
}

/// <summary>Server to client on <c>kiln:skills</c> v1: a game-tree unlock was refused (pre-unlock event or insufficient
/// named pool points). 33.x clients ignore this unknown message id cleanly; 1.0 clients show <paramref name="Reason"/>
/// as a warning toast. Since 1.0 (kiln#393).</summary>
/// <param name="Node">The game-tree node id that was refused.</param>
/// <param name="Reason">The player-facing refusal message.</param>
public sealed record GameNodeRefusedMessage(uint Node, string Reason);

internal static unsafe class GameNodeUnlockingHost
{
    private static bool _started;
    private static bool _armed;
    private static ulong _refusalSeq;
    private static readonly SkillsNative.UnlockRefusal[] RefusalBuf = new SkillsNative.UnlockRefusal[64];

    // Hook for Step 6 (named pools): resolves the pool id of a node, or null for vanilla points.
    internal static Func<uint, string?>? PoolLookup;

    // Test seams for offline unit testing without native host.
    internal static Action<EntityId, uint, string>? NotifyOverride;
    internal static Action<EntityId, uint>? ResyncOverrideForTests;

    public static void Start()
    {
        if (_started) return;
        _started = true;
        EventProducers.Register(typeof(GameNodeUnlockingEvent), "skills.shadow", OnSubscribeCheck, allowPending: true);
        SyncGuard();
    }

    private static string? OnSubscribeCheck()
    {
        var t = SkillsNative.T;
        if (t == null || t->Size < (uint)sizeof(SkillsNative.Table10Guard))
            return "kiln.skills does not expose the pre-unlock guard on this build";
        if (t->ShadowOn() == 0)
            return GameTree.Status?.Reason is { Length: > 0 } why ? why : "skills.shadow hooks are off on this build";
        ArmLocked((SkillsNative.Table10Guard*)t);
        return null;
    }

    private static readonly object ArmGate = new();

    private static void ArmLocked(SkillsNative.Table10Guard* g)
    {
        lock (ArmGate)
        {
            if (_armed || g->SetUnlockGuard == null) return;
            if (g->SetUnlockGuard(0, &OnNativeGuard, null) == SkillsNative.Ok)
                _armed = true;
        }
    }

    private static void DisarmLocked(SkillsNative.Table10Guard* g)
    {
        lock (ArmGate)
        {
            if (!_armed || g->SetUnlockGuard == null) return;
            g->SetUnlockGuard(0, null, null);
            _armed = false;
        }
    }

    public static void SyncGuard()
    {
        var t = SkillsNative.T;
        if (t == null || t->Size < (uint)sizeof(SkillsNative.Table10Guard)) return;
        var g = (SkillsNative.Table10Guard*)t;
        if (Events.HasSubscribers<GameNodeUnlockingEvent>())
        {
            if (!_armed && t->ShadowOn() != 0) ArmLocked(g);
        }
        else if (_armed)
        {
            DisarmLocked(g);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnNativeGuard(uint world, uint entity, uint node, byte curLevel, byte maxLevel, ushort cost,
        byte isShadow, byte* reasonBuf, nuint reasonCap, void* user)
    {
        try
        {
            if (world != 0 || entity == 0 || !Events.HasSubscribers<GameNodeUnlockingEvent>()) return 1;
            var (allow, reason) = Evaluate(new EntityId(entity), node, curLevel, maxLevel, cost, isShadow != 0);
            if (allow) return 1;
            WriteUtf8(reason, reasonBuf, reasonCap);
            return 0;
        }
        catch (Exception ex)
        {
            SkillsInternals.Warn($"GameNodeUnlockingEvent handler error on 0x{node:x8}: {ex.Message}");
            return 1;
        }
    }

    internal static (bool Allow, string Reason) Evaluate(EntityId player, uint node, int curLevel, int maxLevel,
        int cost, bool isShadow)
    {
        var pool = PoolLookup?.Invoke(node);
        var ev = new GameNodeUnlockingEvent(player, node, curLevel, maxLevel, cost, pool, isShadow);
        Events.Post(ev);
        if (!ev.Canceled) return (true, "");
        var reason = string.IsNullOrWhiteSpace(ev.Reason) ? "refused" : ev.Reason.Trim();
        return (false, reason);
    }

    internal static void WriteUtf8(string text, byte* buf, nuint cap)
    {
        if (buf == null || cap == 0) return;
        var max = (int)Math.Min(cap - 1, 191);
        var bytes = Encoding.UTF8.GetBytes(text);
        var n = Math.Min(bytes.Length, max);
        while (n > 0 && n < bytes.Length && (bytes[n] & 0xC0) == 0x80) n--;
        for (var i = 0; i < n; ++i) buf[i] = bytes[i];
        buf[n] = 0;
    }

    /// <summary>Server tick: syncs guard arming and delivers any refused unlock reasons to players.</summary>
    public static void TickServer()
    {
        SyncGuard();
        var t = SkillsNative.T;
        if (t == null || t->Size < (uint)sizeof(SkillsNative.Table10Guard)) return;
        var g = (SkillsNative.Table10Guard*)t;
        if (g->UnlockRefusals == null) return;
        uint count = 0;
        fixed (SkillsNative.UnlockRefusal* b = RefusalBuf)
            g->UnlockRefusals(_refusalSeq, b, (uint)RefusalBuf.Length, &count);
        var n = (int)Math.Min(count, (uint)RefusalBuf.Length);
        for (var i = 0; i < n; ++i)
        {
            ref var r = ref RefusalBuf[i];
            if (r.Seq > _refusalSeq) _refusalSeq = r.Seq;
            if (r.World != 0 || r.Entity == 0) continue;
            string reason;
            fixed (byte* p = r.Reason) reason = ReadNullTerminatedUtf8(p, 192);
            if (string.IsNullOrWhiteSpace(reason)) reason = "refused";
            NotifyPlayer(new EntityId(r.Entity), r.Node, reason);
        }
    }

    internal static void ResyncRemoteClient(EntityId player, uint node)
    {
        if (node == 0 || player.IsNone) return;
        if (ResyncOverrideForTests is { } ov)
        {
            ov(player, node);
            return;
        }
        if (Kiln.Client.Available && Kiln.Client.IsHosting && TalentNet.IsHostEntity(player)) return;
        // Reconcile any locally predicted shadow unlock (1.0 & 33.x clients) and pool totals (1.0 clients).
        GameShadow.ResyncClient(player);
        GameSkillPoolsRuntime.SyncClientForPlayer(player, force: true);
    }

    /// <summary>A reason as the player reads it here. The login guard's "@talents.trimmed:&lt;levels&gt;" (a tree over its
    /// skill points gave levels back) is a text of Kiln's own in the language shown here; any other reason as it is.</summary>
    internal static string Words(string reason)
    {
        const string trimmed = "@talents.trimmed:";
        return reason.StartsWith(trimmed, StringComparison.Ordinal) && int.TryParse(reason.AsSpan(trimmed.Length), out var levels)
            ? KilnText.Plural("talents.trimmed", levels)
            : reason;
    }

    // how long a refusal stays on screen: the login guard's sentence is a long one
    private static int Seconds(string reason) => reason.StartsWith('@') ? 10 : 3;

    internal static void NotifyPlayer(EntityId player, uint node, string reason)
    {
        if (node != 0) ResyncRemoteClient(player, node);
        if (NotifyOverride is { } ov)
        {
            ov(player, node, reason);
            return;
        }
        if (node == 0)
            SkillsInternals.Info($"game-tree login check for entity {player}: {Words(reason)}");
        else
            SkillsInternals.Info($"game-tree unlock 0x{node:x8} for entity {player} refused: {reason}");
        try
        {
            if (Kiln.Client.Available && Kiln.Client.IsHosting && TalentNet.IsHostEntity(player))
            {
                Hud.Toast(Words(reason), ToastKind.Warning, Seconds(reason));
                return;
            }
            if (Network.Available && Network.PeerOf(player) is { State: NetPeerState.Ready } peer &&
                peer.HasChannel(TalentNet.ChannelName) &&
                peer.Properties.TryGetValue(GameTreeGate.KeyPools, out var pv) && pv == "1" &&
                TalentNet.SendRefusal(player, new GameNodeRefusedMessage(node, reason)))
            {
                return;
            }
            if (Chat.Available) Chat.Tell(player, Words(reason));  // a vanilla or older client can't translate: ours
        }
        catch (Exception ex)
        {
            SkillsInternals.Warn($"deliver unlock refusal to {player}: {ex.Message}");
        }
    }

    internal static void OnRefusedMessage(GameNodeRefusedMessage m)
    {
        if (string.IsNullOrWhiteSpace(m.Reason)) return;
        try
        {
            Hud.Toast(Words(m.Reason), ToastKind.Warning, Seconds(m.Reason));
        }
        catch (Exception ex)
        {
            SkillsInternals.Warn($"unlock refusal toast: {ex.Message}");
        }
    }

    private static string ReadNullTerminatedUtf8(byte* p, int max)
    {
        var n = 0;
        while (n < max && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n);
    }

    internal static void ResetForTests()
    {
        NotifyOverride = null;
        ResyncOverrideForTests = null;
        PoolLookup = null;
        _refusalSeq = 0;
        _armed = false;
        _started = false;
        EventProducers.Forget(typeof(GameNodeUnlockingEvent));
    }
}

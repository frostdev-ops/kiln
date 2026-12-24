// SPDX-License-Identifier: MIT
// Read-only per-NPC dialogue snapshot on the client (1.0, kiln#435): reads ui_dialog's per-NPC record map in the
// client world's G38UiPlayData singleton (kiln_knowledge.h local_npc_dialogue_summary / local_npc_dialogue_read;
// native/services/quests/local_npc_dialogue.cpp). Nothing written to game memory, nothing sent to the server, no
// dialogue menu opened, and no topic marked heard. docs/kiln/services/knowledge.md.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>The game's dialogue overhead or option hint kind (<c>uiHintType</c>). Since 1.0.</summary>
public enum LocalNpcDialogueHint : byte
{
    /// <summary>No icon (or already heard).</summary>
    None = 0,
    /// <summary>Minor / hint icon.</summary>
    Hint = 1,
    /// <summary>Attention / side-quest icon.</summary>
    Attention = 2,
    /// <summary>Main-quest icon.</summary>
    MainQuest = 3,
}

/// <summary>Availability of a <see cref="LocalNpcDialogueSnapshot"/>. Since 1.0.</summary>
public enum LocalNpcDialogueStatus
{
    /// <summary>Not available here: <see cref="LocalNpcDialogueSnapshot.Reason"/> says why (a dedicated server, a
    /// game build without the client dialogue symbols, or a fault).</summary>
    Off = 0,
    /// <summary>No client world is running (main menu or loading).</summary>
    NoWorld = 1,
    /// <summary>The client cannot yet answer for this NPC (the first snapshot pass has not finished, the NPC is not
    /// loaded on this client, or the game's evaluation of that NPC was incomplete).</summary>
    Unknown = 2,
    /// <summary>The snapshot holds this NPC's current eligible dialogue options and overhead hint.</summary>
    Ready = 3,
}

/// <summary>One currently eligible dialogue option on a loaded NPC. Since 1.0.</summary>
public sealed class LocalNpcDialogueOption
{
    internal LocalNpcDialogueOption(uint optionId, LocalNpcDialogueHint hint, LocalNpcDialogueHint? staticHint,
        bool? heard, bool isQuestRelated, uint[] questIds)
    {
        OptionId = optionId;
        Hint = hint;
        StaticHint = staticHint;
        Heard = heard;
        IsQuestRelated = isQuestRelated;
        QuestIds = questIds.Length == 0 ? [] : Array.AsReadOnly(questIds);
        DisplayName = $"Option 0x{optionId:x8}";
    }

    /// <summary>The option's id (<c>NpcDialogOptionResourceBase.optionId</c>).</summary>
    public uint OptionId { get; }
    /// <summary>Live hint kind shown by the game right now (<see cref="LocalNpcDialogueHint.None"/> once heard).</summary>
    public LocalNpcDialogueHint Hint { get; }
    /// <summary>Static <c>uiHintType</c> authored in the NPC's dialogue template; null if the template data was not indexed.</summary>
    public LocalNpcDialogueHint? StaticHint { get; }
    /// <summary>Whether the local character has already heard this option (checked in both Shared and Personal scopes,
    /// matching the game); null if the client could not determine it.</summary>
    public bool? Heard { get; }
    /// <summary>True when game data ties this option (via its requirement query, its knowledge unlock operations, or
    /// its own heard id, directly or through named queries) to at least one journal quest step.</summary>
    public bool IsQuestRelated { get; }
    /// <summary>Sorted distinct <c>JournalQuestResource.entryId</c> values whose steps reference this option's
    /// knowledge or queries; empty when <see cref="IsQuestRelated"/> is false.</summary>
    public IReadOnlyList<uint> QuestIds { get; }
    /// <summary>Short display label for logs (never null).</summary>
    public string DisplayName { get; }

    /// <summary>The option id, hint, heard state, and linked quests.</summary>
    public override string ToString()
    {
        var heardText = Heard is true ? "heard" : Heard is false ? "unheard" : "heard?";
        var quests = QuestIds.Count == 0 ? "" : $", quests=[{string.Join(", ", QuestIds.Select(q => $"0x{q:x8}"))}]";
        return $"{DisplayName} ({Hint}, {heardText}{quests})";
    }
}

/// <summary>Read-only dialogue snapshot for one NPC on the client, captured in one call without opening any menu or
/// marking any topic as heard. Since 1.0.</summary>
public sealed class LocalNpcDialogueSnapshot
{
    internal LocalNpcDialogueSnapshot(EntityId npc, LocalNpcDialogueStatus status, string? reason, ulong revision,
        uint knowledgeVersion, LocalNpcDialogueHint overheadHint, LocalNpcDialogueHint strongestOptionHint,
        byte eligibleHintMask, bool isFlame, bool hasQuestConversation, bool dataIndexed,
        LocalNpcDialogueOption[] options)
    {
        Npc = npc;
        DisplayName = npc.IsNone ? "NPC (none)" : $"NPC #{npc.Value}";
        Status = status;
        Reason = reason;
        Revision = revision;
        KnowledgeVersion = knowledgeVersion;
        OverheadHint = overheadHint;
        StrongestOptionHint = strongestOptionHint;
        EligibleHintMask = eligibleHintMask;
        IsFlame = isFlame;
        HasQuestConversation = hasQuestConversation;
        DataIndexed = dataIndexed;
        Options = options.Length == 0 ? [] : Array.AsReadOnly(options);
        foreach (var o in options)
            if (o.IsQuestRelated && o.Heard != true)
            {
                HasUnheardQuestConversation = true;
                break;
            }
    }

    /// <summary>The client entity id that was read.</summary>
    public EntityId Npc { get; }
    /// <summary>Short label for logs (never null).</summary>
    public string DisplayName { get; }
    /// <summary>Whether the snapshot is ready, unknown (loading / out of range / gone), in no world, or off.</summary>
    public LocalNpcDialogueStatus Status { get; }
    /// <summary>Plain-English reason when <see cref="Status"/> is not <see cref="LocalNpcDialogueStatus.Ready"/>; null when ready.</summary>
    public string? Reason { get; }
    /// <summary>True when <see cref="Status"/> is <see cref="LocalNpcDialogueStatus.Ready"/>.</summary>
    public bool IsReady => Status == LocalNpcDialogueStatus.Ready;
    /// <summary>Monotonic snapshot revision; moves only when loaded NPC dialogue state or world/character state changes.</summary>
    public ulong Revision { get; }
    /// <summary>Client knowledge copy version at which this snapshot was taken.</summary>
    public uint KnowledgeVersion { get; }
    /// <summary>Strongest overhead hint kind computed by the game across eligible priority greetings and options.</summary>
    public LocalNpcDialogueHint OverheadHint { get; }
    /// <summary>Strongest live <see cref="LocalNpcDialogueOption.Hint"/> among <see cref="Options"/>.</summary>
    public LocalNpcDialogueHint StrongestOptionHint { get; }
    /// <summary>Bitmask of live hint kinds present in <see cref="Options"/> (<c>1 &lt;&lt; (int)hint</c>).</summary>
    public byte EligibleHintMask { get; }
    /// <summary>True when the NPC record represents a Flame entity.</summary>
    public bool IsFlame { get; }
    /// <summary>True when at least one eligible option is tied to a journal quest in game data.</summary>
    public bool HasQuestConversation { get; }
    /// <summary>True when at least one quest-related eligible option has not been heard yet.</summary>
    public bool HasUnheardQuestConversation { get; }
    /// <summary>True when journal, named-query, and template data were indexed to compute <see cref="LocalNpcDialogueOption.QuestIds"/>.</summary>
    public bool DataIndexed { get; }
    /// <summary>Currently eligible dialogue options on this NPC (empty unless <see cref="IsReady"/>).</summary>
    public IReadOnlyList<LocalNpcDialogueOption> Options { get; }

    /// <summary>The NPC, status, overhead hint, option count, and reason when not ready.</summary>
    public override string ToString() =>
        IsReady
            ? $"{DisplayName}: Ready, overhead={OverheadHint}, options={Options.Count}, quest={HasQuestConversation}"
            : $"{DisplayName}: {Status}{(Reason == null ? "" : $" ({Reason})")}";
}

/// <summary>Client-side read-only snapshot of loaded NPCs' eligible dialogue options and quest conversations (kiln#435).
/// Works in solo, hosted, joined, and on a dedicated server with no mod installed there: nothing is written to game
/// memory, nothing is sent over the network, no menu is opened, and no topic is marked heard. Caches are dropped on
/// world stop/start, character switch, and entity despawn. Since 1.0.</summary>
public static unsafe class LocalNpcDialogue
{
    /// <summary>Capability name reported when the client symbols for this API are resolved.</summary>
    public const string Capability = "quests.local_npc_dialogue";

    private const uint NativeOff = 0, NativeNoWorld = 1, NativeLoading = 2, NativeUnknown = 3, NativeReady = 4; // kiln-game-value: not a game value: Kiln's own C ABI status codes (kiln_knowledge.h)
    private const byte StaticHintUnknown = 0xff; // kiln-game-value: not a game value: Kiln's own C ABI unknown-hint sentinel (kiln_knowledge.h)
    private const byte HeardNo = 1, HeardYes = 2;
    private const byte OptQuestFlag = 1;

    private static readonly object ChangedLock = new();
    private sealed record Subscriber(Action<ulong> Handler, ModContext? Mod);
    private static Subscriber[] _subscribers = [];
    private static readonly HashSet<ModContext> _watchedMods = [];
    private static bool _tickHooked;
    private static ulong _lastDispatchedRevision;

    // Per-revision managed snapshot cache: keeps per-frame polling (e.g. minimap redrawing 28 NPCs at 60 FPS)
    // allocation-free whenever native Status/Revision/KnowledgeVersion did not move.
    private static readonly object CacheLock = new();
    private const int MaxCachedSnapshots = 2048;
    private static nint _cacheTable;
    private static uint _cacheStatus, _cacheWhy, _cacheVersion, _cacheLoadedCount;
    private static ulong _cacheRevision;
    private static IReadOnlyList<EntityId>? _cachedLoadedNpcs;
    private static readonly Dictionary<uint, LocalNpcDialogueSnapshot> _cachedSnapshots = new();

    /// <summary>True when <c>kiln.knowledge</c> exposes the 1.0 client NPC dialogue snapshot entry points.</summary>
    [AnyThread]
    public static bool Available => KnowledgeNative.NpcDialogue(KnowledgeNative.T) != null;

    /// <summary>Cheap monotonic revision number (0 before the first snapshot pass). Moves only when a loaded NPC's
    /// eligible options, overhead hint, heard state, or the client world/character changes.</summary>
    [AnyThread]
    public static ulong Revision => ReadSummary(out _, out _).Revision;

    /// <summary>Aggregate readiness of the client NPC dialogue snapshot.</summary>
    [AnyThread]
    public static LocalNpcDialogueStatus Status
    {
        get
        {
            var s = ReadSummary(out var available, out _);
            return available ? MapStatus(s.Status) : LocalNpcDialogueStatus.Off;
        }
    }

    /// <summary>Raised on the client tick thread whenever <see cref="Revision"/> moves, carrying the new revision.
    /// Subscriptions end automatically when the subscribing mod unloads. Polling stops when no handlers remain.</summary>
    public static event Action<ulong>? Changed
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        add
        {
            if (value is null) return;
            var caller = Assembly.GetCallingAssembly();
            if (!ModContext.TryCallerOrRetired("LocalNpcDialogue.Changed", caller, out var mod, value)) return;
            var hookTick = false;
            lock (ChangedLock)
            {
                if (mod is not null && _watchedMods.Add(mod))
                {
                    if (!mod.TryOnRetiring(() => RemoveMod(mod)))
                    {
                        _watchedMods.Remove(mod);
                        return;
                    }
                }
                _subscribers = [.. _subscribers, new Subscriber(value, mod)];
                if (!_tickHooked)
                {
                    _lastDispatchedRevision = Revision;
                    _tickHooked = true;
                    hookTick = true;
                }
            }
            if (hookTick) Client.Tick += OnClientTick;
        }
        remove
        {
            if (value is null) return;
            var unhookTick = false;
            lock (ChangedLock)
            {
                var i = Array.FindLastIndex(_subscribers, s => s.Handler == value);
                if (i < 0) return;
                _subscribers = [.. _subscribers[..i], .. _subscribers[(i + 1)..]];
                if (_subscribers.Length == 0 && _tickHooked)
                {
                    _tickHooked = false;
                    unhookTick = true;
                }
            }
            if (unhookTick) Client.Tick -= OnClientTick;
        }
    }

    private static void SyncCacheLocked(nint tablePtr, in KnowledgeNative.NpcDialogueSummary sum)
    {
        if (_cacheTable == tablePtr && _cacheStatus == sum.Status && _cacheWhy == sum.Why &&
            _cacheRevision == sum.Revision && _cacheVersion == sum.KnowledgeVersion &&
            _cacheLoadedCount == sum.LoadedNpcs)
            return;
        _cacheTable = tablePtr;
        _cacheStatus = sum.Status;
        _cacheWhy = sum.Why;
        _cacheRevision = sum.Revision;
        _cacheVersion = sum.KnowledgeVersion;
        _cacheLoadedCount = sum.LoadedNpcs;
        _cachedLoadedNpcs = null;
        _cachedSnapshots.Clear();
    }

    /// <summary>Client entity ids of every NPC currently held in the game's dialogue record map on this client (bounded
    /// by loaded NPCs; empty when not ready or in no world).</summary>
    [AnyThread]
    public static IReadOnlyList<EntityId> LoadedNpcs()
    {
        if (!ModContext.TryCaller("LocalNpcDialogue.LoadedNpcs", out _)) return [];
        var t = KnowledgeNative.NpcDialogue(KnowledgeNative.T);
        if (t == null) return [];

        var probe = new KnowledgeNative.NpcDialogueSummary { Size = (uint)sizeof(KnowledgeNative.NpcDialogueSummary) };
        if (t->LocalNpcDialogueSummary(&probe, null, 0, null) != KnowledgeNative.Ok) return [];
        if (probe.Status != NativeReady || probe.LoadedNpcs == 0)
        {
            lock (CacheLock) SyncCacheLocked((nint)t, in probe);
            return [];
        }
        lock (CacheLock)
        {
            SyncCacheLocked((nint)t, in probe);
            if (_cachedLoadedNpcs is { } hit) return hit;
        }

        const uint StackCap = 64u;
        var cap = probe.LoadedNpcs <= StackCap ? StackCap : Math.Min(probe.LoadedNpcs + 16u, 4096u);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var sum = new KnowledgeNative.NpcDialogueSummary { Size = (uint)sizeof(KnowledgeNative.NpcDialogueSummary) };
            uint count = 0;
            int rc;
            EntityId[]? result = null;
            if (cap <= StackCap)
            {
                var stack = stackalloc uint[(int)StackCap];
                rc = t->LocalNpcDialogueSummary(&sum, stack, StackCap, &count);
                if (rc == KnowledgeNative.Ok)
                {
                    if (sum.Status != NativeReady || count == 0) return [];
                    var take = (int)Math.Min(count, StackCap);
                    result = new EntityId[take];
                    for (var i = 0; i < take; i++) result[i] = new EntityId(stack[i]);
                }
            }
            else
            {
                var buf = new uint[cap];
                fixed (uint* p = buf)
                    rc = t->LocalNpcDialogueSummary(&sum, p, cap, &count);
                if (rc == KnowledgeNative.Ok)
                {
                    if (sum.Status != NativeReady || count == 0) return [];
                    var take = (int)Math.Min(count, cap);
                    result = new EntityId[take];
                    for (var i = 0; i < take; i++) result[i] = new EntityId(buf[i]);
                }
            }
            if (rc == KnowledgeNative.Ok && result is not null)
            {
                var ro = Array.AsReadOnly(result);
                lock (CacheLock)
                {
                    SyncCacheLocked((nint)t, in sum);
                    _cachedLoadedNpcs = ro;
                }
                return ro;
            }
            if (rc == KnowledgeNative.BufferTooSmall && count > cap)
            {
                cap = Math.Min(count + 16u, 4096u);
                continue;
            }
            return [];
        }
        return [];
    }

    /// <summary>Reads a complete dialogue snapshot for <paramref name="npc"/> (client entity id) in one call.</summary>
    [AnyThread]
    public static LocalNpcDialogueSnapshot Read(EntityId npc)
    {
        if (!ModContext.TryCaller("LocalNpcDialogue.Read", out _))
        {
            return new LocalNpcDialogueSnapshot(npc, LocalNpcDialogueStatus.Off,
                "the mod has unloaded", 0, 0,
                LocalNpcDialogueHint.None, LocalNpcDialogueHint.None, 0, false, false, false, []);
        }
        var t = KnowledgeNative.NpcDialogue(KnowledgeNative.T);
        if (t == null)
        {
            return new LocalNpcDialogueSnapshot(npc, LocalNpcDialogueStatus.Off,
                "kiln.knowledge is missing or older than 1.0", 0, 0,
                LocalNpcDialogueHint.None, LocalNpcDialogueHint.None, 0, false, false, false, []);
        }

        var sum = new KnowledgeNative.NpcDialogueSummary { Size = (uint)sizeof(KnowledgeNative.NpcDialogueSummary) };
        var sumRc = t->LocalNpcDialogueSummary(&sum, null, 0, null);
        if (sumRc != KnowledgeNative.Ok)
        {
            return new LocalNpcDialogueSnapshot(npc, LocalNpcDialogueStatus.Off,
                $"kiln.knowledge returned {KnowledgeNative.Code(sumRc)}", 0, 0,
                LocalNpcDialogueHint.None, LocalNpcDialogueHint.None, 0, false, false, false, []);
        }
        if (sum.Status != NativeReady)
        {
            lock (CacheLock) SyncCacheLocked((nint)t, in sum);
            return new LocalNpcDialogueSnapshot(npc, MapStatus(sum.Status), Why(sum.Status, sum.Why),
                sum.Revision, sum.KnowledgeVersion,
                LocalNpcDialogueHint.None, LocalNpcDialogueHint.None, 0, false, false, false, []);
        }
        if (npc.IsNone)
        {
            return new LocalNpcDialogueSnapshot(npc, LocalNpcDialogueStatus.Unknown,
                "entity id is none (0)", sum.Revision, sum.KnowledgeVersion,
                LocalNpcDialogueHint.None, LocalNpcDialogueHint.None, 0, false, false, false, []);
        }

        lock (CacheLock)
        {
            SyncCacheLocked((nint)t, in sum);
            if (_cachedSnapshots.TryGetValue(npc.Value, out var cached)) return cached;
        }

        const uint StackOptCap = 32u;
        const uint StackQuestCap = 64u;
        var optCap = StackOptCap;
        var questCap = StackQuestCap;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var info = new KnowledgeNative.NpcDialogueInfo { Size = (uint)sizeof(KnowledgeNative.NpcDialogueInfo) };
            int rc;
            LocalNpcDialogueSnapshot? snap = null;
            if (optCap <= StackOptCap && questCap <= StackQuestCap)
            {
                var opts = stackalloc KnowledgeNative.NpcDialogueOption[(int)StackOptCap];
                var quests = stackalloc uint[(int)StackQuestCap];
                rc = t->LocalNpcDialogueRead(npc.Value, opts, StackOptCap, quests, StackQuestCap, &info);
                if (rc == KnowledgeNative.Ok)
                    snap = BuildSnapshot(npc, in info, opts, StackOptCap, quests, StackQuestCap);
            }
            else
            {
                var opts = new KnowledgeNative.NpcDialogueOption[optCap];
                var quests = new uint[questCap];
                fixed (KnowledgeNative.NpcDialogueOption* op = opts)
                fixed (uint* qp = quests)
                {
                    rc = t->LocalNpcDialogueRead(npc.Value, op, optCap, qp, questCap, &info);
                    if (rc == KnowledgeNative.Ok)
                        snap = BuildSnapshot(npc, in info, op, optCap, qp, questCap);
                }
            }

            if (rc == KnowledgeNative.BufferTooSmall)
            {
                var nextOpt = Math.Max(optCap, info.OptionCount);
                var nextQuest = Math.Max(questCap, info.QuestIdCount);
                if (nextOpt == optCap && nextQuest == questCap) break;
                optCap = Math.Min(nextOpt, 1024u);
                questCap = Math.Min(nextQuest, 16384u);
                continue;
            }
            if (rc != KnowledgeNative.Ok)
            {
                return new LocalNpcDialogueSnapshot(npc, LocalNpcDialogueStatus.Off,
                    $"kiln.knowledge returned {KnowledgeNative.Code(rc)}", 0, 0,
                    LocalNpcDialogueHint.None, LocalNpcDialogueHint.None, 0, false, false, false, []);
            }

            if (snap is not null)
            {
                if (info.Revision == sum.Revision && info.KnowledgeVersion == sum.KnowledgeVersion)
                {
                    lock (CacheLock)
                    {
                        if (_cacheTable == (nint)t && _cacheStatus == NativeReady && _cacheRevision == info.Revision &&
                            _cacheVersion == info.KnowledgeVersion && _cachedSnapshots.Count < MaxCachedSnapshots)
                            _cachedSnapshots[npc.Value] = snap;
                    }
                }
                return snap;
            }
        }

        return new LocalNpcDialogueSnapshot(npc, LocalNpcDialogueStatus.Unknown,
            "dialogue snapshot changed while reading; try again", Revision, 0,
            LocalNpcDialogueHint.None, LocalNpcDialogueHint.None, 0, false, false, false, []);
    }

    private static LocalNpcDialogueSnapshot BuildSnapshot(EntityId npc, in KnowledgeNative.NpcDialogueInfo info,
        KnowledgeNative.NpcDialogueOption* opts, uint optCap, uint* quests, uint questCap)
    {
        var status = MapStatus(info.Status);
        if (status != LocalNpcDialogueStatus.Ready)
        {
            return new LocalNpcDialogueSnapshot(npc, status, Why(info.Status, info.Why),
                info.Revision, info.KnowledgeVersion,
                LocalNpcDialogueHint.None, LocalNpcDialogueHint.None, 0, info.IsFlame != 0,
                false, info.DataIndexed != 0, []);
        }

        var count = (int)Math.Min(info.OptionCount, optCap);
        var managed = count == 0 ? [] : new LocalNpcDialogueOption[count];
        for (var i = 0; i < count; i++)
        {
            var src = opts[i];
            LocalNpcDialogueHint? staticHint = src.StaticHint == StaticHintUnknown
                ? null
                : ClampHint(src.StaticHint);
            bool? heard = src.Heard switch
            {
                HeardNo => false,
                HeardYes => true,
                _ => null,
            };
            uint[] qids;
            if (src.QuestCount == 0 || src.QuestOffset >= questCap)
            {
                qids = [];
            }
            else
            {
                var takeQ = (int)Math.Min(src.QuestCount, questCap - src.QuestOffset);
                qids = new uint[takeQ];
                for (var k = 0; k < takeQ; k++) qids[k] = quests[src.QuestOffset + (uint)k];
            }
            managed[i] = new LocalNpcDialogueOption(src.OptionId, ClampHint(src.Hint), staticHint, heard,
                (src.Flags & OptQuestFlag) != 0, qids);
        }

        return new LocalNpcDialogueSnapshot(npc, LocalNpcDialogueStatus.Ready, null,
            info.Revision, info.KnowledgeVersion, ClampHint(info.OverheadHint),
            ClampHint(info.StrongestOptionHint), info.EligibleHintMask, info.IsFlame != 0,
            info.HasQuestConversation != 0, info.DataIndexed != 0, managed);
    }

    private static KnowledgeNative.NpcDialogueSummary ReadSummary(out bool available, out int rc)
    {
        var t = KnowledgeNative.NpcDialogue(KnowledgeNative.T);
        if (t == null)
        {
            available = false;
            rc = KnowledgeNative.Unavailable;
            return default;
        }
        available = true;
        var sum = new KnowledgeNative.NpcDialogueSummary { Size = (uint)sizeof(KnowledgeNative.NpcDialogueSummary) };
        rc = t->LocalNpcDialogueSummary(&sum, null, 0, null);
        return rc == KnowledgeNative.Ok ? sum : default;
    }

    private static LocalNpcDialogueStatus MapStatus(uint nativeStatus) => nativeStatus switch
    {
        NativeOff => LocalNpcDialogueStatus.Off,
        NativeNoWorld => LocalNpcDialogueStatus.NoWorld,
        NativeReady => LocalNpcDialogueStatus.Ready,
        _ => LocalNpcDialogueStatus.Unknown,
    };

    private static LocalNpcDialogueHint ClampHint(byte raw) =>
        raw <= (byte)LocalNpcDialogueHint.MainQuest ? (LocalNpcDialogueHint)raw : LocalNpcDialogueHint.None;

    private static string? Why(uint nativeStatus, uint why) => nativeStatus switch
    {
        NativeReady => null,
        NativeNoWorld => "no client world (main menu or loading)",
        NativeLoading => "waiting for the first client snapshot pass",
        NativeUnknown => why switch
        {
            6 => "this NPC's dialogue options are still loading or could not be evaluated",
            _ => "NPC entity is not loaded on this client (out of range, despawned, or has no dialogue)",
        },
        _ => why switch
        {
            1 => "a dedicated server has no client dialogue state",
            2 => $"this game build's client dialogue symbols were not found (capability {Capability})",
            3 => "the game's dialogue or query layout did not read on this build",
            4 => "reading the client's dialogue records faulted once: off until the game restarts",
            _ => "kiln.knowledge's client NPC dialogue snapshot is not available",
        },
    };

    private static void OnClientTick(in TickInfo _) => PollChanged();

    internal static void PollChanged()
    {
        Subscriber[] list;
        ulong rev;
        lock (ChangedLock)
        {
            if (_subscribers.Length == 0) return;
            rev = Revision;
            if (rev == _lastDispatchedRevision) return;
            _lastDispatchedRevision = rev;
            list = _subscribers;
        }
        foreach (var s in list)
        {
            if (s.Mod is { Alive: false }) continue;
            try { s.Handler(rev); }
            catch (Exception ex) { KilnLog.Warn($"LocalNpcDialogue.Changed handler threw: {ex.Message}"); }
        }
    }

    private static void RemoveMod(ModContext mod)
    {
        var unhookTick = false;
        lock (ChangedLock)
        {
            _watchedMods.Remove(mod);
            _subscribers = Array.FindAll(_subscribers, s => !ReferenceEquals(s.Mod, mod));
            if (_subscribers.Length == 0 && _tickHooked)
            {
                _tickHooked = false;
                unhookTick = true;
            }
        }
        if (unhookTick) Client.Tick -= OnClientTick;
    }

    internal static void ResetForTests()
    {
        var unhookTick = false;
        lock (ChangedLock)
        {
            _subscribers = [];
            _watchedMods.Clear();
            _lastDispatchedRevision = 0;
            if (_tickHooked)
            {
                _tickHooked = false;
                unhookTick = true;
            }
        }
        lock (CacheLock)
        {
            _cacheTable = 0;
            _cacheStatus = _cacheWhy = _cacheVersion = _cacheLoadedCount = 0;
            _cacheRevision = 0;
            _cachedLoadedNpcs = null;
            _cachedSnapshots.Clear();
        }
        if (unhookTick) Client.Tick -= OnClientTick;
    }
}

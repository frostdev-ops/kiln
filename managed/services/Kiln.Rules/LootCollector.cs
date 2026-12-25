// SPDX-License-Identifier: MIT
// PlayerRules.LootReach and InstantPickup (1.0): a player's reach and instant pickup go to kiln.items' loot pass, and the
// corpses, the world's chests and the wild plants within the player's reach are collected by Kiln, on the tick thread. Ported
// from Greeneye0's Auto Loot (MIT, Copyright (c) 2026 Greeneye0): the offer is accepted first (the scene's things appear
// only then), half a second to fill, then the game's own loot request with its interaction and lock checks on, so the
// game's locks and permissions stand and nothing is duplicated. Kiln takes nothing a quest, a collection or the map notes,
// nothing from player-built storage or a lost backpack, opens no locked chest and pulls up no planted crop.
namespace Kiln;

/// <summary>What the collector reads of one entity's interaction offer.</summary>
internal readonly record struct LootOffer(bool Active, uint Id, uint Verb, uint AcceptedId, uint AcceptedBy);

/// <summary>What the collector needs of the game, so tests stand in for it.</summary>
internal interface ILootCollectWorld
{
    /// <summary>Null when Kiln can collect here, else why not.</summary>
    string? Unavailable();
    /// <summary>A new pass: what was read for the last one is stale.</summary>
    void NewPass();
    /// <summary>Whether the player may collect now: in the game, may edit the world.</summary>
    bool MayCollect(EntityId player);
    /// <summary>The player runs an action (a swing, a grappling hook) that accepting an offer would interrupt.</summary>
    bool Busy(EntityId player);
    /// <summary>The entities the source may collect from, within the radius of the player, nearest first.</summary>
    IReadOnlyList<EntityId> Near(EntityId player, LootSources source, double radius);
    /// <summary>Whether the entity is still loot of this source that Kiln may take (not a lost backpack, not locked, not
    /// planted, not taken already).</summary>
    bool Takeable(EntityId entity, LootSources source);
    LootOffer? Offer(EntityId entity);
    /// <summary>The entity's stacks as a number that changes when they change; 0 when it holds none.</summary>
    ulong Contents(EntityId entity);
    Task<IReadOnlyList<LootKnowledge>?> Knowledge(EntityId entity, EntityId player);
    void Accept(EntityId player, EntityId entity, uint offerId);
    void Loot(EntityId player, EntityId entity, uint offerId);
    void Mark(EntityId entity, EntityId player, LootSources source);
    IDisposable? AddTick(Action<ulong> step);
    long Millis { get; }
}

internal static class LootCollector
{
    internal const ulong PassSteps = 6;  // about a quarter of a second
    internal const long KnowledgeMs = 6000, AcceptMs = 2000, SettleMs = 500, SentMs = 2000, PlantAgainMs = 120_000;
    internal const int MaxTries = 4;

    internal enum Phase { Asking, Ready, Accepting, Settling, Sent, Done, Never }

    internal sealed class Attempt
    {
        public required LootSources Source;
        public Phase Phase;
        public Task<IReadOnlyList<LootKnowledge>?>? Knowledge;
        public long Since;
        public uint OfferId;
        public ulong Contents;
        public int Tries;
        public long Seen;
    }

    private static readonly Dictionary<EntityId, LootReachRule> Reaches = new();
    internal static readonly Dictionary<(EntityId Player, EntityId Entity), Attempt> Attempts = new();
    private static IDisposable? _tick;
    private static ulong _next;
    internal static ILootCollectWorld World = new KilnLootCollectWorld();

    /// <summary>Why <c>lootCollectUnavailable</c>: null when Kiln can collect here.</summary>
    internal static bool Available => World.Unavailable() is null;

    /// <summary>The player's collecting reach in force; null or without a corpse, chest or plant number ends it.</summary>
    internal static void Set(EntityId player, LootReachRule? reach)
    {
        if (reach is { Collects: true }) Reaches[player] = reach;
        else
        {
            Reaches.Remove(player);
            foreach (var key in Attempts.Keys.Where(k => k.Player == player).ToArray()) Attempts.Remove(key);
        }
        if (Reaches.Count > 0) _tick ??= World.AddTick(Step);
        else
        {
            _tick?.Dispose();
            _tick = null;
            Attempts.Clear();
        }
    }

    internal static bool Ticking => _tick is not null;

    /// <summary>A new world: entity ids start again.</summary>
    internal static void Forget()
    {
        Reaches.Clear();
        Attempts.Clear();
        _tick?.Dispose();
        _tick = null;
        _next = 0;
    }

    internal static void Step(ulong step)
    {
        if (step < _next) return;
        _next = step + PassSteps;
        var now = World.Millis;
        World.NewPass();
        foreach (var (player, reach) in Reaches.ToArray())
        {
            if (!World.MayCollect(player)) continue;
            var busy = World.Busy(player);
            if (reach.Corpses is { } c) Around(player, LootSources.Corpses, c, busy, now);
            if (reach.Chests is { } h) Around(player, LootSources.Chests, h, busy, now);
            if (reach.Plants is { } p) Around(player, LootSources.Plants, p, busy, now);
        }
        // what a player walked away from, or what is gone, is forgotten after a while
        foreach (var (key, a) in Attempts.ToArray())
            if (now - a.Seen > (a.Source == LootSources.Plants ? PlantAgainMs : PlantAgainMs * 5)) Attempts.Remove(key);
    }

    private static void Around(EntityId player, LootSources source, double radius, bool busy, long now)
    {
        foreach (var entity in World.Near(player, source, radius))
        {
            var key = (player, entity);
            if (!Attempts.TryGetValue(key, out var a))
            {
                if (!World.Takeable(entity, source)) continue;
                Attempts[key] = new Attempt { Source = source, Phase = Phase.Asking, Knowledge = World.Knowledge(entity, player), Since = now, Seen = now };
                continue;
            }
            // a plant that grew back is a new one
            if (source == LootSources.Plants && a.Phase == Phase.Done && now - a.Since > PlantAgainMs)
            {
                Attempts.Remove(key);
                continue;
            }
            a.Seen = now;
            Advance(player, entity, a, busy, now);
        }
    }

    private static void Advance(EntityId player, EntityId entity, Attempt a, bool busy, long now)
    {
        switch (a.Phase)
        {
            case Phase.Asking:
                if (!a.Knowledge!.IsCompleted)
                {
                    if (now - a.Since > KnowledgeMs) Attempts.Remove((player, entity));
                    return;
                }
                var known = a.Knowledge.IsCompletedSuccessfully ? a.Knowledge.Result : null;
                a.Knowledge = null;
                if (known is null) Attempts.Remove((player, entity));  // asked again on a later pass
                else if (known.Count > 0) a.Phase = Phase.Never;       // left for the player: taking it would not note it
                else a.Phase = Phase.Ready;
                return;

            case Phase.Ready:
                if (busy || OthersTurn(player, entity) || !World.Takeable(entity, a.Source)) return;
                if (World.Offer(entity) is not { Active: true } offer) return;
                World.Accept(player, entity, offer.Id);
                (a.Phase, a.OfferId, a.Since) = (Phase.Accepting, offer.Id, now);
                return;

            case Phase.Accepting:
                if (World.Offer(entity) is { } o && o.AcceptedId == a.OfferId && o.AcceptedBy == player.Value)
                    (a.Phase, a.Since) = (Phase.Settling, now);
                else if (now - a.Since > AcceptMs) Again(entity, a, now);
                return;

            case Phase.Settling:
                if (now - a.Since < SettleMs) return;  // a chest's loot, a quest's item: put in only once accepted
                if (!World.Takeable(entity, a.Source))
                {
                    a.Phase = Phase.Done;
                    return;
                }
                a.Contents = World.Contents(entity);
                World.Mark(entity, player, a.Source);
                World.Loot(player, entity, a.OfferId);
                (a.Phase, a.Since) = (Phase.Sent, now);
                return;

            case Phase.Sent:
                if (now - a.Since < SentMs) return;
                var left = World.Contents(entity);
                // nothing moved (full bags, everything filtered): wait for a change; something moved: it may take the rest
                if (left == 0 || left == a.Contents) (a.Phase, a.Contents, a.Since) = (Phase.Done, left, now);
                else Again(entity, a, now);
                return;

            case Phase.Done:
                if (a.Source != LootSources.Plants && World.Contents(entity) is var holds && holds != a.Contents)
                {
                    a.Contents = holds;
                    if (holds != 0) (a.Phase, a.Tries) = (Phase.Ready, 0);
                }
                return;
        }
    }

    private static void Again(EntityId entity, Attempt a, long now)
    {
        a.Since = now;
        a.Phase = ++a.Tries >= MaxTries ? Phase.Done : Phase.Ready;
        if (a.Phase == Phase.Done) a.Contents = World.Contents(entity);  // given up until what it holds changes
    }

    // Another player is at it: the game gives a container to whoever accepted it last, so nobody else accepts until the
    // first one's loot request has been answered (their filters apply to that request).
    private static bool OthersTurn(EntityId player, EntityId entity) => Attempts.Any(kv =>
        kv.Key.Entity == entity && kv.Key.Player != player && kv.Value.Phase is Phase.Accepting or Phase.Settling or Phase.Sent);
}

/// <summary>What the collector reads and asks of the running game.</summary>
internal sealed class KilnLootCollectWorld : ILootCollectWorld
{
    private const uint Harvest = 0x5e09f8d2, Pick = 0x02e92eeb;  // offer verb ids (Collect is OfferVerbs.Collect)
    // kiln-game-value: kept: keen::ecs::Inventory is 8 stacks of 12 bytes, as kiln.items reads it (items.cpp); the component's size is checked before a read (1.0 loot lane)
    private const int Stacks = 8, StackBytes = 12;               // keen::ecs::Inventory

    private static readonly ReflectedShape OfferShape = new("keen::ecs::InteractionOfferRuntime", ("isOffered", 1), ("isDisabled", 1),
        ("defaultVerbId.value", 4), ("overrideVerbLocaId.value", 4), ("offerId", 4), ("lastAcceptData.offerId", 4), ("lastAcceptData.guestId.id", 4));
    private static readonly ReflectedShape LockShape = new("keen::ecs::InteractionLock", ("requiredItem.value", 4), ("enableWaterLock", 1),
        ("enableToggleLock", 1), ("enableBuffLock", 1), ("enableDaytimeLock", 1));
    private static readonly ReflectedShape UsedShape = new("keen::ecs::DynamicInteractionLock", ("itemUsed", 1));
    private static readonly ReflectedShape TakenShape = new("keen::ecs::DestroyOnLoot", ("shouldDestroy", 1));
    private static readonly ReflectedShape NodeShape = new("keen::ecs::SceneLootNodeId", ("id.value", 4));

    private readonly Dictionary<LootSources, IReadOnlyList<EntityId>> _found = new();

    public void NewPass() => _found.Clear();

    public long Millis => Environment.TickCount64;

    public IDisposable? AddTick(Action<ulong> step) => ServiceTick.Add("kiln.rules loot", (in TickInfo t) => step(t.Step));

    public string? Unavailable()
    {
        if (!Capabilities.Is("gameplay.emit")) return "gameplay.emit is off";
        if (!Capabilities.Is(EntitySet.Capability)) return "world.find is off";
        if (!Capabilities.Is(Kiln.Loot.KnowledgeCapability)) return "items.loot.knowledge is off";
        if (!Kiln.World.HasTemplateReads) return "kiln.world has no template reads";
        foreach (var shape in (ReflectedShape[])[OfferShape, LockShape, UsedShape, TakenShape, NodeShape])
            if (shape.Get().Why is { } why) return why;
        return null;
    }

    public bool MayCollect(EntityId player)
    {
        var p = Players.Find(player);
        return p is not null && (!p.PermissionsKnown || (p.Permissions & PlayerPermissions.EditWorld) != 0);
    }

    public bool Busy(EntityId player)
    {
        // keen::ecs::Actor starts with its current action; 0 there: none
        Span<byte> action = stackalloc byte[4];
        return Kiln.World.TryReadAt(player, "Actor", 0, action) && BitConverter.ToUInt32(action) != 0;
    }

    public IReadOnlyList<EntityId> Near(EntityId player, LootSources source, double radius)
    {
        var component = source switch
        {
            LootSources.Corpses => "DestroyOnLoot",
            LootSources.Chests => "RandomLoot",
            _ => "InteractionOfferRuntime",
        };
        // one pass over the entity map for each source, shared by every player of this pass
        if (!_found.TryGetValue(source, out var all)) _found[source] = all = Kiln.World.Find(component);
        return Nearby.Within(all, player, radius);
    }

    public bool Takeable(EntityId e, LootSources source)
    {
        if (Kiln.World.Has(e, "Actor") || Taken(e) || Locked(e)) return false;
        switch (source)
        {
            case LootSources.Corpses:
                return Kiln.World.Has(e, "DestroyOnLoot") && Kiln.World.Has(e, "Inventory") && !LostBackpack(e);
            case LootSources.Chests:
                return Kiln.World.Has(e, "RandomLoot") && Kiln.World.Has(e, "Inventory") && !Kiln.World.Has(e, "DestroyOnLoot") &&
                    Read(e, "SceneLootNodeId", NodeShape, 0) is > 0;
            default:
                if (Offer(e) is not { } offer || (offer.Verb != Harvest && offer.Verb != Pick && offer.Verb != OfferVerbs.Collect)) return false;
                // a planted crop (any stage of it) is the player's to harvest: the game pulls a young one up
                return !Kiln.World.Has(e, "DynamicGrowth") && !Kiln.World.Has(e, "DynamicUpgrade") && !Kiln.World.Has(e, "DespawnLink") &&
                    !Kiln.World.Has(e, "OwnerRelationship") && !Kiln.World.Has(e, "RandomLoot") &&
                    !(Kiln.World.Has(e, "InteractionToggle") && Kiln.World.Has(e, "DestroyOnState"));  // a switch that breaks
        }
    }

    public LootOffer? Offer(EntityId e)
    {
        var shape = OfferShape.Get();
        if (shape.Why is not null) return null;
        Span<byte> bytes = stackalloc byte[shape.Size];
        if (!Kiln.World.TryReadAt(e, "InteractionOfferRuntime", 0, bytes)) return null;
        var o = shape.Offsets;
        var own = BitConverter.ToUInt32(bytes[o[3]..]);
        return new LootOffer(bytes[o[0]] != 0 && bytes[o[1]] == 0, BitConverter.ToUInt32(bytes[o[4]..]),
            own != 0 ? own : BitConverter.ToUInt32(bytes[o[2]..]), BitConverter.ToUInt32(bytes[o[5]..]), BitConverter.ToUInt32(bytes[o[6]..]));
    }

    public ulong Contents(EntityId e)
    {
        Span<byte> bytes = stackalloc byte[Stacks * StackBytes];
        if (!Kiln.World.TryReadAt(e, "Inventory", 0, bytes)) return 0;
        ulong hash = 0;
        for (var i = 0; i < Stacks; i++)
        {
            var item = BitConverter.ToUInt32(bytes[(i * StackBytes)..]);
            var count = BitConverter.ToUInt32(bytes[(i * StackBytes + 4)..]);
            if (item != 0 && count != 0) hash = unchecked((hash ^ ((ulong)item << 32 | count)) * 0x100000001b3UL) | 1;
        }
        return hash;
    }

    public Task<IReadOnlyList<LootKnowledge>?> Knowledge(EntityId entity, EntityId player)
    {
        try { return Kiln.Loot.Ask(0, entity, player); }
        catch (Exception x) when (x is KilnUnavailableException or ArgumentException)
        {
            return Task.FromResult<IReadOnlyList<LootKnowledge>?>(null);  // asked again later
        }
    }

    public void Accept(EntityId player, EntityId entity, uint offerId) => Gameplay.Inject.Interact(player, entity, offerId);

    // without the bypass: the game's lock and interaction checks stand, so it goes only to whoever it let in
    public void Loot(EntityId player, EntityId entity, uint offerId) =>
        Gameplay.Inject.Loot(player, entity, offerId, lootAll: true, bypassInteraction: false);

    public void Mark(EntityId entity, EntityId player, LootSources source)
    {
        if (Kiln.Loot.HasFilters) Kiln.Loot.MarkContainer(entity, player, source);
    }

    private static uint? Read(EntityId e, string component, ReflectedShape shape, int field)
    {
        var l = shape.Get();
        if (l.Why is not null) return null;
        Span<byte> bytes = stackalloc byte[4];
        var size = component == "SceneLootNodeId" ? 4 : 1;
        if (!Kiln.World.TryReadAt(e, component, l.Offsets[field], bytes[..size])) return null;
        return size == 4 ? BitConverter.ToUInt32(bytes) : bytes[0];
    }

    // taken already and waiting to despawn: asking again would hand its loot out a second time
    private static bool Taken(EntityId e) => Read(e, "DestroyOnLoot", TakenShape, 0) is > 0;

    // Locked: needs an item (Kiln never spends one), water, a switch, a buff or a time of day. A chest once opened is filled.
    private static bool Locked(EntityId e)
    {
        if (Kiln.World.Has(e, "RandomLootLock")) return false;
        var l = LockShape.Get();
        if (l.Why is not null) return true;
        if (Kiln.World.ReadTemplateBytes(e, "InteractionLock") is not { } b) return false;  // no lock on its template
        if (b.Length < l.Size) return true;
        var o = l.Offsets;
        if (b[o[1]] != 0 || b[o[2]] != 0 || b[o[3]] != 0 || b[o[4]] != 0) return true;
        return BitConverter.ToUInt32(b, o[0]) != 0 && Read(e, "DynamicInteractionLock", UsedShape, 0) is not > 0;
    }

    // what a player lost by dying is loot only to its owner's hands (Base_LootContainer_Player_LootCorpse_Tombstone)
    private static bool LostBackpack(EntityId e)
    {
        string? name = null;
        try { name = Spawn.Inspect(e)?.TemplateName; }
        catch (Exception x) when (x is KilnUnavailableException or InvalidOperationException or NotSupportedException) { }
        return name is null || name.Contains("tombstone", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("player", StringComparison.OrdinalIgnoreCase);
    }
}

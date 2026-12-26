// SPDX-License-Identifier: MIT
// Kiln.Quests journal guides (since 1.0): tutorial-style and lore-style journal entries built into the game's native
// JournalRegistryResource.collections (and client-only FbUiBundle.loreCategories for custom lore categories) by kiln-quests
// at boot. Unlock state for unlock="code" guides/pages lives in Kiln.Saves (character data for player scope, world data for
// world scope, owner "kiln-quests", key "guides") so saves survive mod removal and restore quietly when the mod returns.
namespace Kiln;

/// <summary>Which section of the game's journal shows a guide (<c>JournalCollectionResource.isTutorial</c>). Since 1.0.</summary>
public enum GuideKind
{
    /// <summary>The game's Tutorials list (<c>isTutorial = true</c>).</summary>
    Tutorial = 0,
    /// <summary>The game's Lore list, grouped under its <see cref="GuideDefinition.Category"/> (<c>isTutorial = false</c>).</summary>
    Lore = 1,
}

/// <summary>Who owns the unlock state of a <see cref="GuideUnlock.Code"/> guide or page. Since 1.0.</summary>
public enum GuideScope
{
    /// <summary>Each character on this world has its own unlock state (the default).</summary>
    Player = 0,
    /// <summary>One shared unlock state for the whole world.</summary>
    World = 1,
}

/// <summary>How a guide becomes visible in the game's journal. Since 1.0.</summary>
public enum GuideUnlock
{
    /// <summary>Visible from the start (empty <c>knowledgeRequirement</c>; no unlock toast).</summary>
    Start = 0,
    /// <summary>Hidden until server code calls <see cref="Guides.Unlock(QuestHolder, string, string?)"/> (backed by a
    /// generated Bool knowledge id whose live grant shows the game's new-journal-entry notification).</summary>
    Code = 1,
    /// <summary>Visible while the game knowledge or named query in <see cref="GuideDefinition.Knowledge"/> holds.</summary>
    Knowledge = 2,
}

/// <summary>How an individual page of a guide becomes visible in the game's journal. Since 1.0.</summary>
public enum GuidePageUnlock
{
    /// <summary>Uses the guide's own <see cref="GuideDefinition.Unlock"/> rule (the default).</summary>
    Inherit = 0,
    /// <summary>This page is visible from the start regardless of the guide's unlock rule.</summary>
    Start = 1,
    /// <summary>Hidden until server code calls <see cref="Guides.Unlock(QuestHolder, string, string?)"/> with this page's id.</summary>
    Code = 2,
    /// <summary>Visible while the game knowledge or named query in <see cref="GuidePageDefinition.Knowledge"/> holds.</summary>
    Knowledge = 3,
}

/// <summary>The lore category a <see cref="GuideKind.Lore"/> guide belongs to: a vanilla game category tag id (<c>"0x..."</c>),
/// a reference to a custom category (<c>"catId"</c> or <c>"other-mod:catId"</c>), or a new custom category defined by this mod
/// (with <see cref="Title"/> and optional client tile art). Since 1.0.</summary>
public sealed class GuideCategoryDefinition
{
    /// <summary>The category id: a local id (letters, digits, '_' and '-') for a custom category of this mod,
    /// <c>"&lt;mod&gt;:&lt;id&gt;"</c> for another mod's custom category, a vanilla tag id (<c>"0x..."</c>), or a GUID.</summary>
    public string? Id { get; init; }

    /// <summary>Localized label for a new custom lore category defined by this mod. Null when referencing an existing
    /// game or mod category by <see cref="Id"/>.</summary>
    public UiText? Title { get; set; }

    /// <summary>Optional client tile art for a custom lore category (<c>FbUiTileArtConfig</c>): a custom <c>UiTexture</c>
    /// GUID, or a vanilla category tag id (<c>"0x..."</c>) to copy tile art from. Null copies the first vanilla lore
    /// category's tile art.</summary>
    public string? Art { get; set; }

    /// <summary>Tile art pivot (<c>FbUiTileArtConfig.pivot</c>). Null (the default): the copied art's own, or 0.5, 0.5 with a
    /// texture of your own.</summary>
    public (float X, float Y)? Pivot { get; set; }

    /// <summary>Tile art scale tweak (<c>FbUiTileArtConfig.scaleTweak</c>). Null (the default): the copied art's own, or 1
    /// with a texture of your own.</summary>
    public float? Scale { get; set; }

    /// <summary>True when this defines a new custom category with a localized <see cref="Title"/>.</summary>
    public bool IsCustom => Title is not null;

    /// <summary>References a vanilla game lore category by its 32-bit loca tag id.</summary>
    public static GuideCategoryDefinition FromGame(uint tagId) => new() { Id = $"0x{tagId:x8}" };

    /// <summary>References a category by id (<c>"0x..."</c>, a GUID, a local custom category id, or <c>"mod:id"</c>).</summary>
    public static GuideCategoryDefinition Reference(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return new() { Id = id };
    }

    /// <summary>Defines a new custom lore category with a localized title and optional tile art.</summary>
    public static GuideCategoryDefinition Custom(string id, UiText title, string? art = null, (float X, float Y)? pivot = null, float? scale = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(title);
        return new() { Id = id, Title = title, Art = art, Pivot = pivot, Scale = scale };
    }

    /// <summary>The category id.</summary>
    public override string ToString() => Id ?? "";
}

/// <summary>One page of a journal guide (<c>JournalEntryResource</c>). Enshrouded's Document Reader pages through all
/// currently unlocked pages in order. Since 1.0.</summary>
public sealed class GuidePageDefinition
{
    /// <summary>Letters, digits, '_' and '-'. Unique within its guide; feeds the stable deterministic entry id.</summary>
    public required string Id { get; init; }

    /// <summary>Localized page header. Null reuses the guide's <see cref="GuideDefinition.Title"/>.</summary>
    public UiText? Title { get; set; }

    /// <summary>Localized page body text.</summary>
    public UiText Text { get; set; } = "";

    /// <summary>Optional item thumbnail drawn in the Document Reader's item box (<c>JournalEntryResource.itemIconId</c>):
    /// an item <c>"0x..."</c> id, an item GUID, <c>"item:&lt;block&gt;"</c> for an item block of this mod, or
    /// <c>"&lt;mod&gt;:&lt;block&gt;"</c> for another's. Not a game item's name. The game has no arbitrary page-image field.</summary>
    public string? ItemIcon { get; set; }

    /// <summary>Optional voice-over line: a name in the mod's cooked audio, or a GUID.</summary>
    public string? Voice { get; set; }

    /// <summary>How this page becomes visible (default <see cref="GuidePageUnlock.Inherit"/>).</summary>
    public GuidePageUnlock Unlock { get; set; } = GuidePageUnlock.Inherit;

    /// <summary>Knowledge name, <c>"0x..."</c>, or <c>"query:0x..."</c> when <see cref="Unlock"/> is
    /// <see cref="GuidePageUnlock.Knowledge"/>.</summary>
    public string? Knowledge { get; set; }

    /// <summary>The page's display name (its title, else text, else id); never null or empty.</summary>
    public string DisplayName => (Title ?? Text).For(Quests.ChatLanguage) is { Length: > 0 } t ? t : Id;

    /// <summary>The page's id.</summary>
    public override string ToString() => Id;
}

/// <summary>A guide entry in the game's native journal (<c>JournalCollectionResource</c>): tutorial-style or lore-style,
/// with one or more pages, optional custom lore category, and deterministic IDs. Since 1.0.</summary>
public sealed class GuideDefinition
{
    /// <summary>Letters, digits, '_' and '-'. Unique within its mod; feeds the stable deterministic entry id.</summary>
    public required string Id { get; init; }

    /// <summary>Localized guide title shown in the journal list and Document Reader header.</summary>
    public UiText Title { get; set; } = "";

    /// <summary>Tutorial tab or Lore tab (default <see cref="GuideKind.Tutorial"/>).</summary>
    public GuideKind Kind { get; set; } = GuideKind.Tutorial;

    /// <summary>Who owns <see cref="GuideUnlock.Code"/> unlock state (default <see cref="GuideScope.Player"/>).</summary>
    public GuideScope Scope { get; set; } = GuideScope.Player;

    /// <summary>Lore category for <see cref="GuideKind.Lore"/> guides; ignored on <see cref="GuideKind.Tutorial"/>.</summary>
    public GuideCategoryDefinition? Category { get; set; }

    /// <summary>Sort priority in the journal list. Enshrouded sorts collections descending (higher values appear first;
    /// default 50).</summary>
    public int Priority { get; set; } = 50;

    /// <summary>How the guide becomes visible (default <see cref="GuideUnlock.Start"/>).</summary>
    public GuideUnlock Unlock { get; set; } = GuideUnlock.Start;

    /// <summary>Knowledge name, <c>"0x..."</c>, or <c>"query:0x..."</c> when <see cref="Unlock"/> is
    /// <see cref="GuideUnlock.Knowledge"/>.</summary>
    public string? Knowledge { get; set; }

    /// <summary>The guide's pages, in display order. At least one is required.</summary>
    public List<GuidePageDefinition> Pages { get; set; } = new();

    /// <summary>The mod that defined it. Empty before <see cref="Guides.Define"/>, and for one defined outside a mod.</summary>
    public string ModId { get; internal set; } = "";

    /// <summary><c>&lt;modId&gt;:&lt;id&gt;</c>, or just <see cref="Id"/> outside a mod.</summary>
    public string FullId => ModId.Length > 0 ? $"{ModId}:{Id}" : Id;

    /// <summary>The stable deterministic <c>JournalCollectionResource.entryId</c> (<see cref="NativeIds.Guide"/>); 0 when
    /// <see cref="ModId"/> is empty.</summary>
    public uint EntryId => ModId.Length > 0 ? NativeIds.Guide(ModId, Id) : 0u;

    /// <summary>The guide's display name (its title, else <see cref="FullId"/>); never null or empty.</summary>
    public string DisplayName => Title.For(Quests.ChatLanguage) is { Length: > 0 } t ? t : FullId;

    /// <summary>The page with this id (case-sensitive); null when there is none.</summary>
    public GuidePageDefinition? Page(string id) => Pages.Find(p => p.Id.Equals(id, StringComparison.Ordinal));

    /// <summary>The full id, kind and page count.</summary>
    public override string ToString() => $"{FullId} ({Kind}, {Pages.Count} pages)";
}

/// <summary>The answer to a guide unlock or lock request (<see cref="Guides.Unlock(QuestHolder, string, string?)"/>,
/// <see cref="Guides.Lock(QuestHolder, string, string?)"/>). Refusals are not exceptions: <see cref="Reason"/> says why.
/// Since 1.0.</summary>
/// <param name="Ok">True when the request succeeded (including when the guide or page was already in that state).</param>
/// <param name="Reason">Why it was refused; empty when <paramref name="Ok"/>.</param>
/// <param name="Changed">True when the persisted unlock state actually changed.</param>
public sealed record GuideResult(bool Ok, string Reason, bool Changed = false) : IKilnResult
{
    string? IKilnResult.Reason => Ok ? null : Reason;

    internal static GuideResult Yes(bool changed) => new(true, "", changed);
    internal static GuideResult No(string why) => new(false, why);

    /// <summary>"ok", "ok (unchanged)", or "refused:" and the reason.</summary>
    public override string ToString() => Ok ? (Changed ? "ok" : "ok (unchanged)") : $"refused: {Reason}";
}

/// <summary>Unlock status of one page of a journal guide for a holder (<see cref="Guides.State(QuestHolder, string)"/>).
/// Since 1.0.</summary>
/// <param name="Id">The page's id.</param>
/// <param name="DisplayName">The page's display name; never null or empty.</param>
/// <param name="EntryId">The deterministic <c>JournalEntryResource.entryId</c>.</param>
/// <param name="Unlock">The page's unlock mode.</param>
/// <param name="Unlocked">True when the page is currently unlocked for the holder.</param>
/// <param name="NativeBuilt">True when this page was compiled into the game's boot journal.</param>
public sealed record GuidePageState(string Id, string DisplayName, uint EntryId, GuidePageUnlock Unlock, bool Unlocked, bool NativeBuilt)
{
    /// <summary>The page id and unlock state.</summary>
    public override string ToString() => $"{Id}: {(Unlocked ? "unlocked" : "locked")}";
}

/// <summary>Unlock status of a journal guide and its pages for a holder (<see cref="Guides.State(QuestHolder, string)"/>).
/// Since 1.0.</summary>
/// <param name="FullId">The guide's full id (<c>&lt;mod&gt;:&lt;id&gt;</c>).</param>
/// <param name="DisplayName">The guide's display name; never null or empty.</param>
/// <param name="Kind">Tutorial or Lore.</param>
/// <param name="Scope">Player or World.</param>
/// <param name="EntryId">The deterministic <c>JournalCollectionResource.entryId</c>.</param>
/// <param name="CategoryId">The resolved lore category tag id (0 for tutorials or uncategorized lore).</param>
/// <param name="Unlock">The guide's unlock mode.</param>
/// <param name="Unlocked">True when the guide itself is currently unlocked for the holder.</param>
/// <param name="NativeBuilt">True when this guide was compiled into the game's boot journal.</param>
/// <param name="Pages">Each page's state, in order.</param>
public sealed record GuideState(string FullId, string DisplayName, GuideKind Kind, GuideScope Scope, uint EntryId, uint CategoryId,
    GuideUnlock Unlock, bool Unlocked, bool NativeBuilt, IReadOnlyList<GuidePageState> Pages)
{
    /// <summary>The state of one page by id (case-sensitive); null when there is none.</summary>
    public GuidePageState? Page(string id) => Pages.FirstOrDefault(p => p.Id.Equals(id, StringComparison.Ordinal));

    /// <summary>The guide's full id, kind and unlock state.</summary>
    public override string ToString() => $"{FullId} ({Kind}): {(Unlocked ? "unlocked" : "locked")}";
}

/// <summary>Persisted unlock records for <see cref="GuideUnlock.Code"/> guides and pages, per character (or per world).
/// Stored in Kiln.Saves under owner "kiln-quests", key "guides".</summary>
internal sealed class GuideBook
{
    public Dictionary<string, GuideUnlockRecord> Guides { get; set; } = new(StringComparer.Ordinal);
    public long Revision { get; set; }
}

internal sealed class GuideUnlockRecord
{
    public bool Unlocked { get; set; }
    public HashSet<string> Pages { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Native journal guides: tutorial-style and lore-style multi-page entries built into Enshrouded's journal at
/// boot, with server-side unlock/lock control and persistence across mod removal and return. Since 1.0.</summary>
/// <remarks>Enshrouded has no journal-entry "unread" mark or "has read it" state; unlocking a
/// <see cref="GuideUnlock.Code"/> guide live triggers the game's new-journal-entry HUD notification, and returning saves
/// restore unlocked guides quietly without re-notifying.</remarks>
public static class Guides
{
    internal sealed record Entry(GuideDefinition Def, ModContext? Owner, bool FromJson);

    private const string BookKey = "guides";
    internal static readonly Dictionary<string, Entry> Registry = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, GuideBook> SessionBooks = new(StringComparer.Ordinal);
    private static bool _dataFallbackLogged;

    internal static int RegistryCount
    {
        get
        {
            lock (Quests.Gate) return Registry.Count;
        }
    }

    // ----------------------------------------------------------------------------------------- definitions --------

    /// <summary>Registers a journal guide as the calling mod's (it goes away when the mod unloads; unlock state stays in
    /// the world's sidecar). Re-registering an id replaces it. Throws <see cref="ArgumentException"/> for an invalid
    /// definition. Code-defined guides are written for the boot build from the next start, or from the first start when
    /// baked by Kiln.Sdk. Since 1.0.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static GuideDefinition Define(GuideDefinition guide)
    {
        ArgumentNullException.ThrowIfNull(guide);
        if (!QuestsInternals.TryCaller("Guides.Define", out var mod)) return guide;
        // a thread that an event or command handler started names no mod: there the calling code does
        if (mod is null && !ModContext.TryCaller("Guides.Define", System.Reflection.Assembly.GetCallingAssembly(), out mod)) return guide;
        // a mod's own thread or a resumed await too: without the mod's id the guide would have no entry id and never be built
        guide.ModId = mod?.Info.Id ?? guide.ModId;
        return Add(guide, mod, false);
    }

    internal static GuideDefinition AddFromJson(GuideDefinition guide) => Add(guide, null, true);

    private static GuideDefinition Add(GuideDefinition g, ModContext? owner, bool fromJson)
    {
        Validate(g);
        Quests.EnsureStarted();
        var entry = new Entry(g, owner, fromJson);
        if (!QuestsInternals.Register(owner, () => { lock (Quests.Gate) Registry[g.FullId] = entry; },
                () => { lock (Quests.Gate) Quests.RemoveOwn(Registry, g.FullId, cur => ReferenceEquals(cur, entry)); }))
            return g;
        if (!fromJson) NativeExport.Changed(g.ModId);
        QuestsInternals.Info($"guide {g.FullId} defined ({g.Kind}, {g.Scope}, {g.Pages.Count} page(s), unlock {g.Unlock}, owner {owner?.Info.Id ?? (fromJson ? g.ModId + " data" : "kiln")})");
        return g;
    }

    internal static void ForgetBlock(GuideDefinition definition)
    {
        lock (Quests.Gate)
        {
            if (Registry.TryGetValue(definition.FullId, out var current) && !ReferenceEquals(current.Def, definition)) return;
            Registry.Remove(definition.FullId);
        }
        NativeExport.DefinedInData('g', definition.FullId, false);
        NativeExport.Changed(definition.ModId);
    }

    // Called under Quests.Gate by Quests.LoadMod / Quests.CheckMods.
    internal static void RemoveJsonOfLocked(string modId)
    {
        foreach (var k in Registry.Where(kv => kv.Value.FromJson && kv.Value.Def.ModId == modId).Select(kv => kv.Key).ToArray())
            Registry.Remove(k);
    }

    /// <summary>Every guide defined now, ordered by full id. Any thread. Since 1.0.</summary>
    [AnyThread]
    public static IReadOnlyList<GuideDefinition> Definitions
    {
        get
        {
            lock (Quests.Gate) return Registry.Values.Select(e => e.Def).OrderBy(d => d.FullId, StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>A guide by full id (<c>&lt;mod&gt;:&lt;id&gt;</c>), or by its local id when <paramref name="modId"/> is
    /// given or only one mod defines it. Any thread. Since 1.0.</summary>
    [AnyThread]
    public static GuideDefinition? Find(string id, string? modId = null)
    {
        ArgumentNullException.ThrowIfNull(id);
        lock (Quests.Gate)
        {
            if (Registry.TryGetValue(id, out var e)) return e.Def;
            if (modId is { Length: > 0 } && Registry.TryGetValue($"{modId}:{id}", out e)) return e.Def;
            if (id.Contains(':')) return null;
            var m = Registry.Values.Where(x => x.Def.Id.Equals(id, StringComparison.Ordinal)).Take(2).ToArray();
            return m.Length == 1 ? m[0].Def : null;
        }
    }

    // --------------------------------------------------------------------------------- unlock / lock / reads ------

    /// <summary>Unlocks a <see cref="GuideUnlock.Code"/> guide (or a <see cref="GuidePageUnlock.Code"/> page of it) for
    /// <paramref name="holder"/>, persists the unlock, and mirrors it immediately to the game's knowledge (firing the live
    /// journal notification when newly unlocked). A world-scope guide is unlocked for everyone, whoever is named; any other needs a
    /// character and is refused for <see cref="QuestHolder.World"/>. An offline character has it when they come back.
    /// Tick thread. Since 1.0.</summary>
    [TickThreadOnly]
    public static GuideResult Unlock(QuestHolder holder, string guide, string? page = null)
    {
        Game.AssertTickThread();
        ArgumentNullException.ThrowIfNull(guide);
        return SetUnlocked(holder, guide, page, true);
    }

    /// <summary>Unlocks a <see cref="GuideUnlock.Code"/> guide (or page) for a player in game. Tick thread. Since 1.0.</summary>
    [TickThreadOnly]
    public static GuideResult Unlock(Player player, string guide, string? page = null)
    {
        ArgumentNullException.ThrowIfNull(player);
        return Unlock(QuestHolder.Of(player), guide, page);
    }

    /// <summary>Locks a previously unlocked <see cref="GuideUnlock.Code"/> guide (or <see cref="GuidePageUnlock.Code"/>
    /// page) for <paramref name="holder"/>, updates persisted state, and revokes the mirrored knowledge immediately.
    /// Tick thread. Since 1.0.</summary>
    [TickThreadOnly]
    public static GuideResult Lock(QuestHolder holder, string guide, string? page = null)
    {
        Game.AssertTickThread();
        ArgumentNullException.ThrowIfNull(guide);
        return SetUnlocked(holder, guide, page, false);
    }

    /// <summary>Locks a <see cref="GuideUnlock.Code"/> guide (or page) for a player in game. Tick thread. Since 1.0.</summary>
    [TickThreadOnly]
    public static GuideResult Lock(Player player, string guide, string? page = null)
    {
        ArgumentNullException.ThrowIfNull(player);
        return Lock(QuestHolder.Of(player), guide, page);
    }

    /// <summary>True when <paramref name="guide"/> (or its <paramref name="page"/>) is currently unlocked for
    /// <paramref name="holder"/>. Returns false when the guide or page is not defined. Tick thread. Since 1.0.</summary>
    [TickThreadOnly]
    public static bool IsUnlocked(QuestHolder holder, string guide, string? page = null)
    {
        Game.AssertTickThread();
        ArgumentNullException.ThrowIfNull(guide);
        if (Find(guide) is not { } def) return false;
        var book = Read(Owner(def, holder));
        if (page is null) return GuideUnlocked(def, holder, book);
        var p = def.Page(page);
        return p is not null && PageUnlocked(def, p, holder, book);
    }

    /// <summary>True when <paramref name="guide"/> (or its <paramref name="page"/>) is currently unlocked for a player in
    /// game. Tick thread. Since 1.0.</summary>
    [TickThreadOnly]
    public static bool IsUnlocked(Player player, string guide, string? page = null)
    {
        ArgumentNullException.ThrowIfNull(player);
        return IsUnlocked(QuestHolder.Of(player), guide, page);
    }

    /// <summary>The current unlock state of <paramref name="guide"/> and all of its pages for <paramref name="holder"/>;
    /// null when no such guide is defined. Tick thread. Since 1.0.</summary>
    [TickThreadOnly]
    public static GuideState? State(QuestHolder holder, string guide)
    {
        Game.AssertTickThread();
        ArgumentNullException.ThrowIfNull(guide);
        return Find(guide) is { } def ? StateOf(def, holder) : null;
    }

    /// <summary>The current unlock state of <paramref name="guide"/> and its pages for a player in game; null when not
    /// defined. Tick thread. Since 1.0.</summary>
    [TickThreadOnly]
    public static GuideState? State(Player player, string guide)
    {
        ArgumentNullException.ThrowIfNull(player);
        return State(QuestHolder.Of(player), guide);
    }

    /// <summary>The current unlock state of every defined guide for <paramref name="holder"/>, ordered by full id.
    /// Tick thread. Since 1.0.</summary>
    [TickThreadOnly]
    public static IReadOnlyList<GuideState> States(QuestHolder holder)
    {
        Game.AssertTickThread();
        var list = new List<GuideState>();
        foreach (var def in Definitions) list.Add(StateOf(def, holder));
        return list;
    }

    /// <summary>The current unlock state of every defined guide for a player in game. Tick thread. Since 1.0.</summary>
    [TickThreadOnly]
    public static IReadOnlyList<GuideState> States(Player player)
    {
        ArgumentNullException.ThrowIfNull(player);
        return States(QuestHolder.Of(player));
    }

    private static GuideResult SetUnlocked(QuestHolder holder, string guide, string? page, bool unlock)
    {
        if (Find(guide) is not { } def) return GuideResult.No($"no guide \"{guide}\"");
        if (def.Scope == GuideScope.Player && (holder.IsNone || holder.IsWorld))
            return GuideResult.No($"guide \"{def.FullId}\" is each character's own: name a player, or give it GuideScope.World");
        var owner = Owner(def, holder);
        bool changed;
        if (page is null)
        {
            if (def.Unlock != GuideUnlock.Code)
                return GuideResult.No($"guide \"{def.FullId}\" unlock is {def.Unlock}, not Code");
            var book = unlock ? BookOf(owner) : Read(owner);
            if (unlock)
            {
                if (!book.Guides.TryGetValue(def.FullId, out var rec))
                    book.Guides[def.FullId] = rec = new GuideUnlockRecord();
                changed = !rec.Unlocked;
                rec.Unlocked = true;
            }
            else
            {
                changed = book.Guides.TryGetValue(def.FullId, out var rec) && rec.Unlocked;
                if (changed)
                {
                    rec!.Unlocked = false;
                    if (rec.Pages.Count == 0) book.Guides.Remove(def.FullId);
                }
            }
            if (changed) book.Revision++;
        }
        else
        {
            if (def.Page(page) is not { } p) return GuideResult.No($"guide \"{def.FullId}\" has no page \"{page}\"");
            if (p.Unlock == GuidePageUnlock.Inherit)
                return GuideResult.No($"page \"{page}\" of \"{def.FullId}\" inherits the guide's unlock; call without a page id");
            if (p.Unlock != GuidePageUnlock.Code)
                return GuideResult.No($"page \"{page}\" of \"{def.FullId}\" unlock is {p.Unlock}, not Code");
            var book = unlock ? BookOf(owner) : Read(owner);
            if (unlock)
            {
                if (!book.Guides.TryGetValue(def.FullId, out var rec))
                    book.Guides[def.FullId] = rec = new GuideUnlockRecord();
                changed = rec.Pages.Add(p.Id);
            }
            else
            {
                changed = book.Guides.TryGetValue(def.FullId, out var rec) && rec.Pages.Remove(p.Id);
                if (changed && !rec!.Unlocked && rec.Pages.Count == 0) book.Guides.Remove(def.FullId);
            }
            if (changed) book.Revision++;
        }
        if (changed)
        {
            QuestsInternals.Info($"{owner.Key} guide {def.FullId}{(page is null ? "" : "." + page)}: {(unlock ? "unlocked" : "locked")}");
            if (NativeQuests.Guide(def.FullId) is { } ng) Mirror(def, ng, holder, quiet: false);
        }
        return GuideResult.Yes(changed);
    }

    private static GuideState StateOf(GuideDefinition def, QuestHolder holder)
    {
        var book = Read(Owner(def, holder));
        var ng = NativeQuests.Guide(def.FullId);
        var guideUnlocked = GuideUnlocked(def, holder, book);
        var pages = new List<GuidePageState>(def.Pages.Count);
        foreach (var p in def.Pages)
        {
            var np = ng?.Pages.FirstOrDefault(x => x.Id.Equals(p.Id, StringComparison.Ordinal));
            var entryId = np?.EntryId ?? (def.ModId.Length > 0 ? NativeIds.GuidePage(def.ModId, def.Id, p.Id) : 0u);
            var unlocked = p.Unlock == GuidePageUnlock.Inherit ? guideUnlocked : PageUnlocked(def, p, holder, book);
            pages.Add(new GuidePageState(p.Id, p.DisplayName, entryId, p.Unlock, unlocked, np is not null));
        }
        return new GuideState(def.FullId, def.DisplayName, def.Kind, def.Scope, ng?.EntryId ?? def.EntryId,
            ng?.CategoryId ?? CategoryIdOf(def), def.Unlock, guideUnlocked, ng is not null, pages);
    }

    // `holder` is who asks, also for a world-scope guide: its code unlocks are the world's (`book`), a knowledge rule is what
    // the asking player's journal checks.
    private static bool GuideUnlocked(GuideDefinition def, QuestHolder holder, GuideBook book) => def.Unlock switch
    {
        GuideUnlock.Start => true,
        GuideUnlock.Code => book.Guides.TryGetValue(def.FullId, out var r) && r.Unlocked,
        GuideUnlock.Knowledge => KnowledgeHolds(holder, def.ModId, def.Knowledge),
        _ => false,
    };

    private static bool PageUnlocked(GuideDefinition def, GuidePageDefinition p, QuestHolder holder, GuideBook book) => p.Unlock switch
    {
        GuidePageUnlock.Inherit => GuideUnlocked(def, holder, book),
        GuidePageUnlock.Start => true,
        GuidePageUnlock.Code => book.Guides.TryGetValue(def.FullId, out var r) && r.Pages.Contains(p.Id),
        GuidePageUnlock.Knowledge => KnowledgeHolds(holder, def.ModId, p.Knowledge),
        _ => false,
    };

    private static bool KnowledgeHolds(QuestHolder holder, string modId, string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec) || !Knowledge.Available) return false;
        if (!spec.Contains(':') && modId.Length > 0 && NativeQuests.KnowledgeId(modId, spec) is { } kid)
        {
            try { return Knowledge.For(holder.IsWorld ? EntityId.None : holder.Entity).Has(kid); }
            catch (NotSupportedException) { return false; }
        }
        return QuestObjectives.KnowledgeHolds(holder, spec);
    }

    // ------------------------------------------------------------------------------- native knowledge mirror ------

    internal static void Resync(QuestHolder holder, bool quiet)
    {
        if (!Knowledge.Available) return;
        foreach (var def in Definitions)
            if (NativeQuests.Guide(def.FullId) is { } ng) Mirror(def, ng, holder, quiet);
    }

    internal static void ResyncAll(IReadOnlyList<QuestHolder> online, Func<QuestHolder, bool> isQuiet)
    {
        if (!Knowledge.Available) return;
        foreach (var def in Definitions)
        {
            if (NativeQuests.Guide(def.FullId) is not { } ng) continue;
            if (ng.Scope == "world") Mirror(def, ng, QuestHolder.World, quiet: false);
            else foreach (var h in online) Mirror(def, ng, h, isQuiet(h));
        }
    }

    private static void Mirror(GuideDefinition def, NativeGuideInfo ng, QuestHolder holder, bool quiet)
    {
        if (!Knowledge.Available) return;
        var world = ng.Scope == "world";
        if (!world && holder.Entity.IsNone) return;
        if (ng.Unlock != "code" && ng.Pages.All(p => p.Unlock != "code")) return;  // nothing of it is Kiln's to keep
        var scope = world ? Knowledge.World : Knowledge.For(holder.Entity);
        var owner = world ? QuestHolder.World : holder;
        var rec = Read(owner).Guides.GetValueOrDefault(def.FullId);
        if (ng.Unlock == "code" && ng.UnlockId != 0)
            NativeQuests.ApplyWanted(scope, new NativeWanted($"g.{def.Id}.unlock", ng.UnlockId, rec?.Unlocked == true ? 1u : 0u), quiet);
        foreach (var p in ng.Pages)
            if (p.Unlock == "code" && p.UnlockId != 0)
                NativeQuests.ApplyWanted(scope, new NativeWanted($"g.{def.Id}.{p.Id}.unlock", p.UnlockId, rec?.Pages.Contains(p.Id) == true ? 1u : 0u), quiet);
    }

    /// <summary>Player-scope guide unlocks live in the character's save, so a guide unlocked on another world comes along
    /// when the character joins here. Clear any player-scope code-unlock knowledge that this world's guide book does not
    /// hold, matching <see cref="QuestCharacters"/>.</summary>
    internal static void ClearOtherWorld(PlayerJoinedEvent e)
    {
        if (!Quests.ServerSide || RegistryCount == 0 || !Knowledge.Available) return;
        var who = QuestHolder.Of(e.Player);
        if (who.Character.IsNone) return;
        var scope = Knowledge.For(e.Player.Entity);
        var book = Read(who);
        foreach (var def in Definitions)
        {
            if (def.Scope == GuideScope.World || NativeQuests.Guide(def.FullId) is not { } ng) continue;
            var rec = book.Guides.GetValueOrDefault(def.FullId);
            var ids = new List<uint>();
            if (ng.Unlock == "code" && ng.UnlockId != 0 && rec?.Unlocked != true) ids.Add(ng.UnlockId);
            foreach (var p in ng.Pages)
                if (p.Unlock == "code" && p.UnlockId != 0 && rec?.Pages.Contains(p.Id) != true) ids.Add(p.UnlockId);
            if (ids.Count == 0) continue;
            var cleared = 0;
            foreach (var id in ids)
            {
                try
                {
                    if (scope.Get(id) is not { Value: not 0 }) continue;
                    var bad = id;
                    scope.Revoke(id).ContinueWith(t => QuestsInternals.Warn($"guide knowledge 0x{bad:x8} from another world: {t.Exception?.GetBaseException().Message}"),
                        TaskContinuationOptions.OnlyOnFaulted);
                    cleared++;
                }
                catch (NotSupportedException)
                {
                    return;
                }
            }
            if (cleared > 0) QuestsInternals.Info($"{who.Key} guide {def.FullId}: {cleared} knowledge id(s) from another world cleared: not unlocked in this world");
        }
    }

    // -------------------------------------------------------------------------------------------- persistence ------

    private static QuestHolder Owner(GuideDefinition g, QuestHolder h) => g.Scope == GuideScope.World ? QuestHolder.World : h;

    /// <summary>The holder's book to write in, made (and from then on saved) when there is none.</summary>
    internal static GuideBook BookOf(QuestHolder h) => Book(h, true)!;

    /// <summary>The holder's book to read; an empty one that is saved nowhere when there is none, so a world or character that
    /// never unlocked a guide has nothing of it in its save.</summary>
    private static GuideBook Read(QuestHolder h) => (h.IsNone ? null : Book(h, false)) ?? new GuideBook();

    private static GuideBook? Book(QuestHolder h, bool create)
    {
        if (!h.IsWorld && h.Account == 0 && h.Character.IsNone) return create ? Session(h.Key) : SessionBooks.GetValueOrDefault(h.Key);
        try
        {
            return QuestsInternals.RunAs(QuestsInternals.DataOwner, () =>
                !h.IsWorld ? CharacterBook(h, create) : create ? WorldData.Get<GuideBook>(BookKey) : WorldData.TryGet<GuideBook>(BookKey, out var w) ? w : null);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or InvalidDataException)
        {
            if (!_dataFallbackLogged)
            {
                _dataFallbackLogged = true;
                QuestsInternals.Warn($"guide unlock state stays in memory: {e.Message}");
            }
            return create ? Session(h.Key) : SessionBooks.GetValueOrDefault(h.Key);
        }
    }

    private static GuideBook? CharacterBook(QuestHolder h, bool create)
    {
        var c = h.Character;
        if (c.IsNone && h.Entity.IsNone && !SyntheticInput.IsSynthetic(h)) c = CharacterData.LastOf(h.Account);
        if (c.IsNone || c.IsAccountOnly)
        {
            var account = h.Account != 0 ? h.Account : c.Account;
            return create ? PlayerData.Get<GuideBook>(account, BookKey) : PlayerData.TryGet<GuideBook>(account, BookKey, out var a) ? a : null;
        }
        if (!CharacterData.Contains(c, BookKey)) CharacterData.MigrateFromPlayerData(c, BookKey, QuestCharacters.LegacyIds(h));
        return create ? CharacterData.Get<GuideBook>(c, BookKey) : CharacterData.TryGet<GuideBook>(c, BookKey, out var b) ? b : null;
    }

    private static GuideBook Session(string key)
    {
        if (!SessionBooks.TryGetValue(key, out var b)) SessionBooks[key] = b = new GuideBook();
        return b;
    }

    internal static void ClearSessionBooksForTests() => SessionBooks.Clear();

    // -------------------------------------------------------------------------------------------- validation -------

    private static void CheckId(string? id, string what)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))
            throw new ArgumentException($"{what} id \"{id}\": letters, digits, '_' and '-'");
    }

    private static bool ValidText(UiText? text) =>
        text is not null && text.Languages.Count > 0 && text.Languages.All(lang => !string.IsNullOrWhiteSpace(text.For(lang)));

    private static void Validate(GuideDefinition g)
    {
        CheckId(g.Id, "guide");
        if (!ValidText(g.Title)) throw new ArgumentException($"guide {g.Id}: title must be non-empty text");
        if (g.Priority < 0) throw new ArgumentException($"guide {g.Id}: priority {g.Priority} must be 0 or more");
        if (g.Unlock == GuideUnlock.Knowledge && string.IsNullOrWhiteSpace(g.Knowledge))
            throw new ArgumentException($"guide {g.Id}: knowledge is required when unlock is Knowledge");
        if (g.Category is { } cat)
        {
            if (cat.IsCustom)
            {
                CheckId(cat.Id, $"guide {g.Id}: category");
                if (!ValidText(cat.Title)) throw new ArgumentException($"guide {g.Id}: category title must be non-empty text");
                if (cat.Pivot is { } pivot && !(float.IsFinite(pivot.X) && float.IsFinite(pivot.Y)))
                    throw new ArgumentException($"guide {g.Id}: category pivot must be finite numbers");
                if (cat.Scale is { } scale && !float.IsFinite(scale))
                    throw new ArgumentException($"guide {g.Id}: category scale must be a finite number");
            }
            else if (string.IsNullOrWhiteSpace(cat.Id))
            {
                throw new ArgumentException($"guide {g.Id}: category needs an id");
            }
        }
        if (g.Pages.Count == 0) throw new ArgumentException($"guide {g.Id}: at least one page is required");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in g.Pages)
        {
            if (p is null) throw new ArgumentException($"guide {g.Id}: page cannot be null");
            CheckId(p.Id, $"guide {g.Id}: page");
            if (!ids.Add(p.Id)) throw new ArgumentException($"guide {g.Id}: page \"{p.Id}\" twice");
            if (!ValidText(p.Text)) throw new ArgumentException($"guide {g.Id} page {p.Id}: text must be non-empty");
            if (p.Title is not null && !ValidText(p.Title))
                throw new ArgumentException($"guide {g.Id} page {p.Id}: title must be non-empty when set");
            if (p.Unlock == GuidePageUnlock.Knowledge && string.IsNullOrWhiteSpace(p.Knowledge))
                throw new ArgumentException($"guide {g.Id} page {p.Id}: knowledge is required when unlock is Knowledge");
        }
    }

    private static uint CategoryIdOf(GuideDefinition def)
    {
        if (def.Kind != GuideKind.Lore || def.Category?.Id is not { Length: > 0 } id) return 0u;
        if (id.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && uint.TryParse(id.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out var hex))
            return hex;
        if (Guid.TryParse(id, out var g) && g != Guid.Empty) return NativeIds.Fnv(g);
        if (id.IndexOf(':') is var colon and > 0 && colon + 1 < id.Length)
            return NativeIds.GuideCategory(id[..colon], id[(colon + 1)..]);
        return def.ModId.Length > 0 ? NativeIds.GuideCategory(def.ModId, id) : 0u;
    }
}

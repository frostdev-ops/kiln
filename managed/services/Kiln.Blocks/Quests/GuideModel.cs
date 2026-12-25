// SPDX-License-Identifier: MIT
// Journal guides as blocks: tutorial-style and lore-style multi-page entries in the game's own journal, written as block
// records (C#) or in blocks/*.json ("guides"), lowered to GuideDefinition (QuestCompiler.cs). Built at boot by
// kiln-quests.dll into JournalRegistryResource.collections (and client-only FbUiBundle.loreCategories for custom lore
// categories), so players need the mod (clients "mod"). Since 1.0.
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>A journal guide: tutorial-style or lore-style multi-page entry in Enshrouded's native journal, with its own
/// paging, localized titles and text, optional item thumbnail per page, and optional custom lore category. The block's name
/// is the guide's id (letters, digits, '_' and '-'): keep it and its page ids so saves and unlocks stay stable. Players
/// need the mod (<c>clients</c> "mod"); a block in <c>blocks/*.json</c> builds on the first start, and one in C# builds on
/// the first start when baked by Kiln.Sdk (otherwise on the next start). Since 1.0.</summary>
[BlockClients(ClientsLevel.Mod)]
public sealed record GuideBlock : IQuestBlock
{
    /// <summary>The guide title shown in the journal list and Document Reader header. Required.</summary>
    [JsonConverter(typeof(UiTextConverter))]
    public required UiText Title { get; init; }

    /// <summary>Tutorial tab or Lore tab (default <see cref="GuideKind.Tutorial"/>).</summary>
    public GuideKind Kind { get; init; } = GuideKind.Tutorial;

    /// <summary>Who owns <see cref="GuideUnlock.Code"/> unlock state (default <see cref="GuideScope.Player"/>).</summary>
    public GuideScope Scope { get; init; } = GuideScope.Player;

    /// <summary>Lore category for <see cref="GuideKind.Lore"/> guides: a vanilla category tag id (<c>"0x..."</c>), a
    /// reference to a custom category (<c>"catId"</c> or <c>"other-mod:catId"</c>), or a new custom category object with
    /// localized <see cref="GuideCategoryBlock.Title"/> and optional tile art. Ignored on tutorials.</summary>
    [JsonConverter(typeof(GuideCategoryConverter))]
    public GuideCategoryBlock? Category { get; init; }

    /// <summary>Sort order in the journal list. Enshrouded sorts collections descending (higher appears first; default 50).</summary>
    public int Priority { get; init; } = 50;

    /// <summary>How the guide becomes visible: from the start (default), by server code (<see cref="Guides.Unlock(QuestHolder, string, string?)"/>),
    /// or by game knowledge/query.</summary>
    public GuideUnlock Unlock { get; init; } = GuideUnlock.Start;

    /// <summary>Knowledge name, <c>"0x..."</c>, or <c>"query:0x..."</c> when <see cref="Unlock"/> is
    /// <see cref="GuideUnlock.Knowledge"/>.</summary>
    public string? Knowledge { get; init; }

    /// <summary>The guide's pages, in display order. At least one is required; page ids are unique within the guide.</summary>
    public required IReadOnlyList<GuidePageBlock> Pages { get; init; }
}

/// <summary>One page of a <see cref="GuideBlock"/>. Since 1.0.</summary>
public sealed record GuidePageBlock
{
    /// <summary>Letters, digits, '_' and '-'; unique within its guide. Keep it so saves and unlocks stay stable.</summary>
    public required string Id { get; init; }

    /// <summary>Localized page header. Null reuses the guide's <see cref="GuideBlock.Title"/>.</summary>
    [JsonConverter(typeof(UiTextConverter))]
    public UiText? Title { get; init; }

    /// <summary>Localized page body text. Required.</summary>
    [JsonConverter(typeof(UiTextConverter))]
    public required UiText Text { get; init; }

    /// <summary>Optional item thumbnail drawn in the Document Reader's item box (<c>JournalEntryResource.itemIconId</c>):
    /// an item block of this mod (by name or handle) or of another (<c>"mod:name"</c>), a <c>"0x..."</c> item id, or an item
    /// GUID. A game item's name is refused: the journal is built before those names load. The game's journal entry format has
    /// no arbitrary page-image field.</summary>
    public ItemRef? ItemIcon { get; init; }

    /// <summary>Optional voice-over line: a name of the mod's cooked audio, or a GUID.</summary>
    public string? Voice { get; init; }

    /// <summary>How this page becomes visible (default <see cref="GuidePageUnlock.Inherit"/>).</summary>
    public GuidePageUnlock Unlock { get; init; } = GuidePageUnlock.Inherit;

    /// <summary>Knowledge name, <c>"0x..."</c>, or <c>"query:0x..."</c> when <see cref="Unlock"/> is
    /// <see cref="GuidePageUnlock.Knowledge"/>.</summary>
    public string? Knowledge { get; init; }
}

/// <summary>A lore category reference or custom category definition on <see cref="GuideBlock.Category"/>. Converts
/// implicitly from a string id (<c>"0x..."</c>, <c>"catId"</c>, or <c>"other-mod:catId"</c>). Since 1.0.</summary>
public sealed record GuideCategoryBlock
{
    /// <summary>Local category id (for a custom category in this mod), <c>"&lt;mod&gt;:&lt;id&gt;"</c>, a vanilla category
    /// tag id (<c>"0x..."</c>), or a GUID.</summary>
    public required string Id { get; init; }

    /// <summary>Localized label for a new custom lore category defined by this mod. Leave null to reference an existing
    /// category by <see cref="Id"/>.</summary>
    [JsonConverter(typeof(UiTextConverter))]
    public UiText? Title { get; init; }

    /// <summary>Optional client tile art for a custom category (<c>FbUiTileArtConfig</c>): a custom <c>UiTexture</c> GUID
    /// or a vanilla category tag id (<c>"0x..."</c>) to copy tile art from.</summary>
    public string? Art { get; init; }

    /// <summary>Optional <c>[x, y]</c> tile art pivot (<c>FbUiTileArtConfig.pivot</c>). Null: the copied art's own, or 0.5, 0.5
    /// with a texture of your own.</summary>
    public float[]? Pivot { get; init; }

    /// <summary>Optional tile art scale tweak (<c>FbUiTileArtConfig.scaleTweak</c>). Null: the copied art's own, or 1 with a
    /// texture of your own.</summary>
    public float? Scale { get; init; }

    /// <summary>A string id converts to a category reference.</summary>
    public static implicit operator GuideCategoryBlock(string id) => new() { Id = id };

    /// <summary>References a vanilla game lore category by its 32-bit loca tag id.</summary>
    public static GuideCategoryBlock FromGame(uint tagId) => new() { Id = $"0x{tagId:x8}" };

    /// <summary>Defines a new custom lore category with a localized title and optional tile art.</summary>
    public static GuideCategoryBlock Custom(string id, UiText title, string? art = null, float[]? pivot = null, float? scale = null) =>
        new() { Id = id, Title = title, Art = art, Pivot = pivot, Scale = scale };
}

/// <summary>What <see cref="Blocks.Define(string, GuideBlock)"/> gives back for a journal guide. Since 1.0.</summary>
public sealed class GuideHandle : BlockHandle<GuideBlock>
{
    internal GuideHandle(string mod, string name, Guid guid, string gameName, GuideBlock block, GuideDefinition definition)
        : base(mod, name, guid, gameName, block) => Definition = definition;

    /// <summary>The guide definition registered with <see cref="Guides"/>.</summary>
    public GuideDefinition Definition { get; }

    /// <summary><c>&lt;mod&gt;:&lt;name&gt;</c>, for <see cref="Guides.Unlock(QuestHolder, string, string?)"/>,
    /// <see cref="Guides.Lock(QuestHolder, string, string?)"/>, <see cref="Guides.IsUnlocked(QuestHolder, string, string?)"/>
    /// and <see cref="Guides.State(QuestHolder, string)"/>.</summary>
    public string FullId => $"{Mod}:{Name}";

    /// <summary>The deterministic <c>JournalCollectionResource.entryId</c> (<see cref="NativeIds.Guide"/>).</summary>
    public uint EntryId => Definition.EntryId;

    /// <summary>The guide's display name; never null or empty.</summary>
    public string DisplayName => Definition.DisplayName;

    /// <summary>Converts to the underlying <see cref="GuideDefinition"/>.</summary>
    public static implicit operator GuideDefinition(GuideHandle handle) => handle.Definition;
}

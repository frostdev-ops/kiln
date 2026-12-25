// SPDX-License-Identifier: MIT
// Journal guide blocks (GuideBlock, blocks/*.json "guides"): lowering to GuideDefinition, itemIcon resolution (mod item
// blocks, hex ids, GUIDs, non-item refusal), custom & vanilla categories, JSON parity, clients:"mod" requirement, and
// ForgetBlock / NativeExport data-file ownership.
using Xunit;

namespace Kiln.BlockTests;

public sealed class GuideBlockTests
{
    private static ModBlocks Mod() => new("guide-blocks-test", 1) { ManifestClients = "mod" };

    private static BlockHandle Add(ModBlocks mod, string name, IBlock block)
    {
        var h = Compiler.Lower(mod, name, block).Handle;
        mod.Handles[name] = h;
        return h;
    }

    private static GuideHandle Guide(GuideBlock g, ModBlocks? mod = null, string name = "welcome") =>
        (GuideHandle)Compiler.Lower(mod ?? Mod(), name, g).Handle;

    private static BlockError Refused(Action act) => Assert.Throws<BlockError>(act);

    [Fact]
    public void Tutorial_and_lore_guides_lower_in_csharp_and_json_equally()
    {
        var mod = Mod();
        var gem = Add(mod, "gem", new ItemBlock { Name = "Gem" });

        var cs = new GuideBlock
        {
            Title = UiText.Of(("en", "Field Guide"), ("de", "Feldhandbuch")),
            Kind = GuideKind.Lore,
            Scope = GuideScope.World,
            Priority = 85,
            Category = GuideCategoryBlock.Custom("mod_lore", UiText.Of(("en", "Mod Lore"), ("de", "Mod-Wissen")), art: "0x0e0bc447", pivot: [0.1f, -0.2f], scale: 1.25f),
            Unlock = GuideUnlock.Code,
            Pages =
            [
                new GuidePageBlock { Id = "intro", Title = "Overview", Text = "Page one", ItemIcon = "gem" },
                new GuidePageBlock { Id = "secret", Text = "Page two", ItemIcon = "0x12345678", Unlock = GuidePageUnlock.Code },
            ],
        };

        const string json = """
            {
              "title": { "en": "Field Guide", "de": "Feldhandbuch" },
              "kind": "lore",
              "scope": "world",
              "priority": 85,
              "category": { "id": "mod_lore", "title": { "en": "Mod Lore", "de": "Mod-Wissen" }, "art": "0x0e0bc447", "pivot": [0.1, -0.2], "scale": 1.25 },
              "unlock": "code",
              "pages": [
                { "id": "intro", "title": "Overview", "text": "Page one", "itemIcon": "gem" },
                { "id": "secret", "text": "Page two", "itemIcon": "0x12345678", "unlock": "code" }
              ]
            }
            """;

        var fromJson = BlockJson.Parse<GuideBlock>(json);
        var lowCs = Compiler.Lower(mod, "field-guide", cs);
        var lowJson = Compiler.Lower(mod, "field-guide", fromJson);
        Assert.Equal(lowCs.Low.Json.ToJsonString(), lowJson.Low.Json.ToJsonString());

        var handle = (GuideHandle)lowCs.Handle;
        Assert.Equal("guide-blocks-test:field-guide", handle.FullId);
        Assert.Equal(NativeIds.Guide("guide-blocks-test", "field-guide"), handle.EntryId);
        Assert.Equal("Field Guide", handle.DisplayName);

        var def = handle.Definition;
        Assert.Equal(GuideKind.Lore, def.Kind);
        Assert.Equal(GuideScope.World, def.Scope);
        Assert.Equal(85, def.Priority);
        Assert.Equal(GuideUnlock.Code, def.Unlock);
        Assert.NotNull(def.Category);
        Assert.True(def.Category!.IsCustom);
        Assert.Equal("mod_lore", def.Category.Id);
        Assert.Equal("Mod-Wissen", def.Category.Title!.For("de"));
        Assert.Equal("0x0e0bc447", def.Category.Art);
        Assert.Equal((0.1f, -0.2f), def.Category.Pivot);
        Assert.Equal(1.25f, def.Category.Scale);
        Assert.Equal($"0x{BlockIds.Fnv(gem.Guid):x8}", def.Pages[0].ItemIcon);
        Assert.Equal("0x12345678", def.Pages[1].ItemIcon);
        Assert.Equal(GuidePageUnlock.Code, def.Pages[1].Unlock);
    }

    [Fact]
    public void Category_accepts_string_reference_and_from_game_helper()
    {
        var fromStr = BlockJson.Parse<GuideBlock>("""
            {
              "title": "Lore",
              "kind": "lore",
              "category": "0x0e0bc447",
              "pages": [{ "id": "p1", "text": "Body" }]
            }
            """);
        var h1 = Guide(fromStr, name: "lore-str");
        Assert.NotNull(h1.Definition.Category);
        Assert.False(h1.Definition.Category!.IsCustom);
        Assert.Equal("0x0e0bc447", h1.Definition.Category.Id);

        var h2 = Guide(new GuideBlock
        {
            Title = "Lore 2",
            Kind = GuideKind.Lore,
            Category = GuideCategoryBlock.FromGame(0x0e0bc447u),
            Pages = [new GuidePageBlock { Id = "p1", Text = "Body" }],
        }, name: "lore-game");
        Assert.Equal("0x0e0bc447", h2.Definition.Category!.Id);
    }

    [Fact]
    public void Validation_refuses_bad_fields_non_item_icons_and_low_clients()
    {
        var mod = Mod();
        Add(mod, "frost", new StatusBlock { Name = "Frost", Seconds = 4 });
        Add(mod, "my-guide", new GuideBlock { Title = "T", Pages = [new GuidePageBlock { Id = "p1", Text = "Hi" }] });

        // GuideBlock cannot be referenced as an ItemRef in another block
        var notItem = Refused(() => Compiler.Lower(mod, "bad-quest", new QuestBlock
        {
            Name = "Q",
            Steps = [new StepBlock { Id = "s", Text = "x", Objective = Goal.Collect("my-guide") }],
        }));
        Assert.Contains("not an item", notItem.Message);

        // Non-item block in itemIcon is refused
        var badIconBlock = Refused(() => Guide(new GuideBlock
        {
            Title = "T",
            Pages = [new GuidePageBlock { Id = "p1", Text = "Body", ItemIcon = "frost" }],
        }, mod));
        Assert.Equal("pages[0].itemIcon", badIconBlock.Field);

        // Unresolvable plain item name is refused clearly
        var unknownIcon = Refused(() => Guide(new GuideBlock
        {
            Title = "T",
            Pages = [new GuidePageBlock { Id = "p1", Text = "Body", ItemIcon = "not-a-hex-or-block" }],
        }, mod));
        Assert.Equal("pages[0].itemIcon", unknownIcon.Field);

        // Missing pages, duplicate page id, missing knowledge, low clients
        Assert.Equal("pages", Refused(() => Guide(new GuideBlock { Title = "T", Pages = [] })).Field);
        Assert.Equal("pages[1].id", Refused(() => Guide(new GuideBlock
        {
            Title = "T",
            Pages = [new GuidePageBlock { Id = "p1", Text = "A" }, new GuidePageBlock { Id = "p1", Text = "B" }],
        })).Field);
        Assert.Equal("knowledge", Refused(() => Guide(new GuideBlock
        {
            Title = "T",
            Unlock = GuideUnlock.Knowledge,
            Pages = [new GuidePageBlock { Id = "p1", Text = "A" }],
        })).Field);

        var lowClients = new ModBlocks("low-clients", 1) { ManifestClients = "kiln" };
        Assert.Throws<BlockError>(() => Guide(new GuideBlock
        {
            Title = "T",
            Pages = [new GuidePageBlock { Id = "p1", Text = "A" }],
        }, lowClients));
    }

    // [0, 0] is a pivot; not given, the build keeps the copied tile art's own.
    [Fact]
    public void Category_art_values_are_the_blocks_or_none()
    {
        var h = Guide(new GuideBlock
        {
            Title = "T",
            Kind = GuideKind.Lore,
            Category = GuideCategoryBlock.Custom("own", "Own"),
            Pages = [new GuidePageBlock { Id = "p1", Text = "Body" }],
        }, name: "unset");
        Assert.Null(h.Definition.Category!.Pivot);
        Assert.Null(h.Definition.Category.Scale);
        var zero = Guide(new GuideBlock
        {
            Title = "T",
            Kind = GuideKind.Lore,
            Category = GuideCategoryBlock.Custom("own", "Own", pivot: [0f, 0f]),
            Pages = [new GuidePageBlock { Id = "p1", Text = "Body" }],
        }, name: "zero");
        Assert.Equal((0f, 0f), zero.Definition.Category!.Pivot);
    }

    [Fact]
    public void AfterCommit_registers_with_Guides_and_Forget_cleans_up()
    {
        var mod = new ModBlocks("guide-commit-test", 1) { ManifestClients = "mod" };
        mod.Compiling.Add("data-guide");
        var lowered = Compiler.Lower(mod, "data-guide", new GuideBlock
        {
            Title = "Data Guide",
            Pages = [new GuidePageBlock { Id = "p1", Text = "From blocks json" }],
        });
        mod.Handles["data-guide"] = lowered.Handle;
        try
        {
            lowered.Low.RunAfterCommitForTests();
            var found = Guides.Find("guide-commit-test:data-guide");
            Assert.NotNull(found);
            Assert.Equal("Data Guide", found!.DisplayName);
        }
        finally
        {
            QuestCompiler.Forget(mod);
        }
        Assert.Null(Guides.Find("guide-commit-test:data-guide"));
    }
}

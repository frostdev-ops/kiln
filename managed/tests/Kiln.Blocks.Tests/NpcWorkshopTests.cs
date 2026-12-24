// SPDX-License-Identifier: MIT
// Villager own workshops, profession labels, menu tabs, placement preview models, reads, multi-mod isolation,
// unload/reload, and backward compatibility (1.0).
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln.TestKit;
using Xunit;

namespace Kiln.BlockTests;

public sealed class NpcWorkshopTests : IDisposable
{
    private readonly MenuReadyHost _host = new();
    private readonly IReadyHost _wasHost = BlockRuntime.Host;
    private readonly FakeMenuStore _store = new();
    private readonly CapturingSink _sink = new();
    private readonly ModContext? _outer = ModContext.CurrentMod;
    private readonly List<ModContext> _contexts = [];

    public NpcWorkshopTests()
    {
        BlockRuntime.Host = _host;
        StationMenuCompiler.ResetForTests();
        StationMenuRuntime.ResetForTests();
        StationMenuStore.ResetForTests();
        StationMenuStore.TestBackend = _store;
        StationMenuRuntime.AutoTick = false;
        Lowered._sinkOverride = _sink;
    }

    public void Dispose()
    {
        GameLanguageSource.ResetForTests();
        Lowered._sinkOverride = null;
        ModContext.CurrentMod = _outer;
        StationMenuStore.TestBackend = null;
        StationMenuStore.ResetForTests();
        StationMenuRuntime.ResetForTests();
        StationMenuCompiler.ResetForTests();
        StationMenuRuntime.AutoTick = true;
        BlockRuntime.Host = _wasHost;
    }

    private sealed class CapturingSink : Lowered.ILoweredSink
    {
        public readonly List<RecipeDefinition> Recipes = [];
        public void Program(ulong owner, Guid guid, byte[] blob) { }
        public void Clone(ulong owner, string section, JsonObject def) { }
        public void Item(ulong owner, ItemDefinition d) { }
        public void Recipe(ulong owner, RecipeDefinition d) => Recipes.Add(d);
    }

    private static ModBlocks Ledger(string id, ulong owner = 7) => new(id, owner) { ManifestClients = "mod", OwnedByMod = true };

    private ModContext Context(string id, ulong owner)
    {
        var c = HostAccess.CreateContext(new ModInfo(id, id, "1", AppContext.BaseDirectory), owner, AppContext.BaseDirectory);
        _contexts.Add(c);
        return c;
    }

    private static UiText Text(params (string Language, string Text)[] texts) => new(texts.ToDictionary(t => t.Language, t => t.Text));

    private static StationMenuTabBlock Tab(string key, params StationMenuSetBlock[] sets) =>
        new() { Key = key, Name = Text(("en", "Baked"), ("de", "Gebäck")), Sets = sets };

    private static StationMenuSetBlock Set(string key, params string[] recipes) =>
        new() { Key = key, Recipes = recipes.Select(r => (StationRecipeRef)r).ToList() };

    private void InGame(string state = "registered")
    {
        _host.Items.Clear();
        foreach (var b in StationMenuCompiler.LiveBindings())
            _host.Items.Add(new ContentDefinition(ContentKind.Recipes, b.Recipe, b.Id, b.Name, state, ["server"], "test", null));
    }

    [Fact]
    public void OwnWorkshop_sets_workshop_label_reads_and_targets_recipes_without_seconds()
    {
        var mod = Ledger("bakery");
        var baker = (NpcHandle)Compiler.Define(mod, "baker", new NpcBlock
        {
            Name = "Bram",
            Body = Bodies.Fisher,
            Roster = new RosterBlock
            {
                OwnWorkshop = true,
                Profession = Text(("en", "Baker"), ("de", "Bäcker")),
                SummonTool = "Bram's Bell",
                Description = "Bakes warm loaves.",
            },
        });

        var expectedGuid = BlockIds.Derive("bakery", "npc-workshop", "baker");
        var expectedId = BlockIds.Fnv(expectedGuid);
        var expectedLabelTag = BlockIds.Fnv(BlockIds.Derive("bakery", "npcworkshoplabel", "baker"));

        // Reads on NpcHandle ("every do has a get")
        Assert.True(baker.HasOwnWorkshop);
        Assert.Equal(expectedGuid, baker.WorkshopGuid);
        Assert.Equal(expectedId, baker.WorkshopId);
        Assert.Equal(expectedLabelTag, baker.WorkshopLabelTag);
        Assert.Equal("Baker", baker.ProfessionDisplayName);
        Assert.Equal("Bäcker", baker.ProfessionDisplayNameIn("de-de"));
        Assert.Equal("Baker", baker.ProfessionDisplayNameIn("en-us"));
        Assert.NotNull(baker.Profession);

        // Lowered boot file has workshop:<guid> and localized workshopLabel
        var (_, low, _) = Compiler.Lower(Ledger("bakery"), "baker", baker.Block);
        Assert.Equal($"workshop:{expectedGuid}", low.Json["npc"]!["roster"]!["workshop"]!.GetValue<string>());
        Assert.Equal("Baker", low.Json["npc"]!["roster"]!["workshopLabel"]!["en"]!.GetValue<string>());
        Assert.Equal("Bäcker", low.Json["npc"]!["roster"]!["workshopLabel"]!["de"]!.GetValue<string>());
        Assert.Equal($"0x{expectedId:x8}", low.Json["workshop"]!["id"]!.GetValue<string>());
        Assert.True(low.Json["workshop"]!["npc"]!.GetValue<bool>());

        // Recipes target the villager by handle OR by block name, with NO Seconds required (instant craft)
        Compiler.Define(mod, "bread", new ItemBlock
        {
            Name = "Sourdough Bread",
            Recipe = new RecipeBlock
            {
                Station = baker,
                Needs = { ["Material_T1_Wood_Logs"] = 1 },
            },
        });
        Compiler.Define(mod, "pie", new ItemBlock
        {
            Name = "Berry Pie",
            Recipe = new RecipeBlock
            {
                Station = "baker",
                Needs = { ["Material_T1_Wood_Logs"] = 2 },
            },
        });

        Assert.Equal(2, _sink.Recipes.Count);
        foreach (var r in _sink.Recipes)
        {
            Assert.Equal($"workshop:{expectedGuid}", r.Station);
            Assert.Equal(Bodies.Fisher.Workshop, r.Menu);
            Assert.Equal("bakery.baker.tool", r.StationItem);
            Assert.True(r.NpcWorkshop);
            Assert.Equal(expectedLabelTag, r.WorkshopNameTag);
            Assert.Null(r.Duration);
            var json = NewContent.ToJson(r);
            Assert.True(json["npcWorkshop"]!.GetValue<bool>());
            Assert.Equal($"0x{expectedLabelTag:x8}", json["workshopNameTag"]!.GetValue<string>());
        }
    }

    [Fact]
    public void OwnWorkshop_without_profession_uses_villager_name_tag_and_never_empty_display_name()
    {
        var mod = Ledger("bakery");
        var baker = (NpcHandle)Compiler.Define(mod, "baker", new NpcBlock
        {
            Name = "Bram",
            Names = new Dictionary<string, string> { ["de"] = "Bram der Bäcker" },
            Body = Bodies.Fisher,
            Roster = new RosterBlock { OwnWorkshop = true },
        });

        var expectedNameTag = BlockIds.Fnv(BlockIds.Derive("bakery", "npcname", "baker"));
        Assert.Null(baker.Profession);
        Assert.Equal("Bram", baker.ProfessionDisplayName);
        Assert.Equal("Bram der Bäcker", baker.ProfessionDisplayNameIn("de-de"));
        Assert.Equal(expectedNameTag, baker.WorkshopLabelTag);

        var (_, low, _) = Compiler.Lower(Ledger("bakery"), "baker", baker.Block);
        Assert.Null(low.Json["npc"]!["roster"]!["workshopLabel"]);
    }

    [Fact]
    public void Vendor_uses_villagers_own_workshop_by_default()
    {
        var mod = Ledger("bakery");
        var baker = (NpcHandle)Compiler.Define(mod, "baker", new NpcBlock
        {
            Name = "Bram",
            Body = Bodies.Fisher,
            Roster = new RosterBlock { OwnWorkshop = true, Profession = "Baker" },
            Vendor = new VendorBlock
            {
                Sells = { ["Material_T1_Metal_Scraps"] = Price.Of("Material_T1_Wood_Logs", 2) },
            },
        });

        var r = Assert.Single(_sink.Recipes);
        Assert.Equal($"workshop:{baker.WorkshopGuid}", r.Station);
        Assert.Equal(Bodies.Fisher.Workshop, r.Menu);
        Assert.Equal("bakery.baker.tool", r.StationItem);
        Assert.True(r.NpcWorkshop);
        Assert.Equal(baker.WorkshopLabelTag, r.WorkshopNameTag);
    }

    [Fact]
    public void Json_block_form_supports_ownWorkshop_profession_menu_and_previewModel()
    {
        var json = """
            {
              "name": "Bram",
              "body": "fisher",
              "roster": {
                "ownWorkshop": true,
                "profession": { "en": "Baker", "de": "Bäcker" },
                "menu": { "workshop": "0x07ce61f0" },
                "previewModel": "item:NPC_Townsfolk_Male_Villager_01_Blacksmith"
              }
            }
            """;
        var block = JsonSerializer.Deserialize<NpcBlock>(json, BlockJsonAccess.Options)!;
        var mod = Ledger("bakery");
        var baker = (NpcHandle)Compiler.Define(mod, "baker", block);

        Assert.True(baker.HasOwnWorkshop);
        Assert.Equal("Baker", baker.ProfessionDisplayName);
        Assert.Equal("Bäcker", baker.ProfessionDisplayNameIn("de"));
        Assert.Equal("item:NPC_Townsfolk_Male_Villager_01_Blacksmith", baker.PreviewModel);

        Compiler.Define(mod, "loaf", new ItemBlock
        {
            Name = "Loaf",
            Recipe = new RecipeBlock { Station = "baker", Needs = { ["Material_T1_Wood_Logs"] = 1 } },
        });
        var r = Assert.Single(_sink.Recipes);
        Assert.Equal("0x07ce61f0", r.Menu);

        var (_, low, _) = Compiler.Lower(Ledger("bakery"), "baker", block);
        var refs = low.Json["npc"]!["roster"]!["summonItem"]!["refs"]!;
        Assert.Equal("item:NPC_Townsfolk_Male_Villager_01_Blacksmith", refs["equipment.cursorModel"]!.GetValue<string>());
        Assert.Equal("item:NPC_Townsfolk_Male_Villager_01_Blacksmith", refs["equipment.cursorSkinnedModel"]!.GetValue<string>());
    }

    [Fact]
    public void PreviewModel_supports_item_field_guid_and_gltf_and_refuses_bad_values()
    {
        var guid = "12345678-1234-4123-8123-123456789abc";

        var (_, byItemField, _) = Compiler.Lower(Ledger("pv"), "a", new NpcBlock
        {
            Name = "A", Body = Bodies.Fisher, Roster = new RosterBlock { PreviewModel = "item:Prop_Crate.iconModel" },
        });
        Assert.Equal("item:Prop_Crate.iconModel", byItemField.Json["npc"]!["roster"]!["summonItem"]!["refs"]!["equipment.cursorModel"]!.GetValue<string>());
        Assert.Equal("none", byItemField.Json["npc"]!["roster"]!["summonItem"]!["refs"]!["equipment.cursorSkinnedModel"]!.GetValue<string>());

        var (_, byGuid, _) = Compiler.Lower(Ledger("pv"), "b", new NpcBlock
        {
            Name = "B", Body = Bodies.Fisher, Roster = new RosterBlock { PreviewModel = guid },
        });
        Assert.Equal(guid, byGuid.Json["npc"]!["roster"]!["summonItem"]!["refs"]!["equipment.cursorModel"]!.GetValue<string>());
        Assert.Equal("none", byGuid.Json["npc"]!["roster"]!["summonItem"]!["refs"]!["equipment.cursorSkinnedModel"]!.GetValue<string>());

        var (_, byGltf, _) = Compiler.Lower(Ledger("pv"), "c", new NpcBlock
        {
            Name = "C", Body = Bodies.Fisher, Roster = new RosterBlock { PreviewModel = "models/baker.glb" },
        });
        var expectedGltfGuid = BlockIds.Derive("pv", "model", "models/baker").ToString();
        Assert.Equal(expectedGltfGuid, byGltf.Json["npc"]!["roster"]!["summonItem"]!["refs"]!["equipment.cursorModel"]!.GetValue<string>());
        Assert.Equal("none", byGltf.Json["npc"]!["roster"]!["summonItem"]!["refs"]!["equipment.cursorSkinnedModel"]!.GetValue<string>());

        // With a real mod directory, BlockFiles.InMod verifies file presence and rejects missing files.
        var dir = Path.Combine(Path.GetTempPath(), $"kiln-npc-preview-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "models"));
            File.WriteAllBytes(Path.Combine(dir, "models", "baker.glb"), [0x67, 0x6c, 0x54, 0x46]);
            var withDir = new ModBlocks("pv-dir", 7) { ManifestClients = "mod", OwnedByMod = true, BootDirectory = dir };
            var (_, realGltf, _) = Compiler.Lower(withDir, "c", new NpcBlock
            {
                Name = "C", Body = Bodies.Fisher, Roster = new RosterBlock { PreviewModel = "models/baker.glb" },
            });
            Assert.Equal(BlockIds.Derive("pv-dir", "model", "models/baker").ToString(),
                realGltf.Json["npc"]!["roster"]!["summonItem"]!["refs"]!["equipment.cursorModel"]!.GetValue<string>());
            var missingErr = Assert.Throws<BlockError>(() => Compiler.Lower(withDir, "missing", new NpcBlock
            {
                Name = "M", Body = Bodies.Fisher, Roster = new RosterBlock { PreviewModel = "models/missing.glb" },
            }));
            Assert.Equal("roster.previewModel", missingErr.Field);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }

        foreach (var bad in new[] { "", "item:", "not-a-model", Guid.Empty.ToString(), "../escape.glb" })
        {
            var err = Assert.Throws<BlockError>(() => Compiler.Lower(Ledger("pv"), "bad", new NpcBlock
            {
                Name = "Bad", Body = Bodies.Fisher, Roster = new RosterBlock { PreviewModel = bad },
            }));
            Assert.Equal("roster.previewModel", err.Field);
        }
    }

    [Fact]
    public void Custom_menu_tabs_inline_and_runtime_layers_work_for_villager_and_clean_up_on_unload()
    {
        var mod = Ledger("bakery", owner: 7);
        var baker = (NpcHandle)Compiler.Define(mod, "baker", new NpcBlock
        {
            Name = "Bram",
            Body = Bodies.Fisher,
            Roster = new RosterBlock
            {
                OwnWorkshop = true,
                Profession = "Baker",
                Menu = new MenuBlock
                {
                    Like = StationKind.Kitchen,
                    Tabs = [Tab("breads", Set("main", "loaf"))],
                },
            },
        });
        Compiler.Define(mod, "loaf", new ItemBlock
        {
            Name = "Loaf",
            Recipe = new RecipeBlock
            {
                Station = baker,
                MenuKey = "loaf",
                Needs = { ["Material_T1_Wood_Logs"] = 1 },
            },
        });

        InGame();
        _host.Apply();
        var inline = Assert.Single(_store.Layers.Values);
        Assert.Equal(baker.WorkshopId, inline.Workshop);
        Assert.Contains("\"key\":\"breads\"", inline.Record);
        Assert.Contains("\"key\":\"bakery:loaf\"", inline.Record);

        // Runtime overlay via StationMenus.DefineForNpc + Find + LayersForNpc
        var other = Context("season-mod", 9);
        ModContext.CurrentMod = other;
        var res = StationMenus.DefineForNpc(baker, new StationMenuDefinition
        {
            Key = "holiday",
            Tabs = [Tab("festive", Set("main", "bakery:loaf"))],
        });
        Assert.True(res.Ok, res.Reason);
        var found = StationMenus.Find("holiday");
        Assert.NotNull(found);
        Assert.Null(found.Station);
        Assert.Same(baker, found.Npc);
        Assert.Equal("holiday (season-mod, 1 tab)", found.DisplayName);
        Assert.Single(StationMenus.LayersForNpc(baker));

        // Unloading other mod drops its layer while keeping baker's inline tabs
        ModContext.CurrentMod = _outer;
        other.Retire();
        StationMenuRuntime.Pump();
        Assert.Empty(StationMenus.LayersForNpc(baker));
        Assert.Single(_store.Layers);

        // Reloading bakery (new ledger owner) drops baker's inline tabs too
        mod.Owner = 8;
        StationMenuRuntime.Pump();
        Assert.Empty(_store.Layers);
    }

    [Fact]
    public void Two_mods_with_same_villager_name_get_distinct_workshops_and_isolated_unload()
    {
        var modA = Ledger("mod-a", owner: 11);
        var modB = Ledger("mod-b", owner: 12);
        var npcA = (NpcHandle)Compiler.Define(modA, "crafter", new NpcBlock
        {
            Name = "Ada", Body = Bodies.Fisher,
            Roster = new RosterBlock { OwnWorkshop = true, Profession = "Baker", Menu = new MenuBlock { Tabs = [Tab("t", Set("s", "r1"))] } },
        });
        var npcB = (NpcHandle)Compiler.Define(modB, "crafter", new NpcBlock
        {
            Name = "Ben", Body = Bodies.Fisher,
            Roster = new RosterBlock { OwnWorkshop = true, Profession = "Tailor", Menu = new MenuBlock { Tabs = [Tab("t", Set("s", "r1"))] } },
        });
        Compiler.Define(modA, "item1", new ItemBlock { Name = "Loaf", Recipe = new RecipeBlock { Station = npcA, MenuKey = "r1", Needs = { ["Material_T1_Wood_Logs"] = 1 } } });
        Compiler.Define(modB, "item1", new ItemBlock { Name = "Cloak", Recipe = new RecipeBlock { Station = npcB, MenuKey = "r1", Needs = { ["Material_T1_Wood_Logs"] = 1 } } });

        Assert.NotEqual(npcA.WorkshopGuid, npcB.WorkshopGuid);
        Assert.NotEqual(npcA.WorkshopId, npcB.WorkshopId);

        InGame();
        _host.Apply();
        Assert.Equal(2, _store.Layers.Count);

        // Unloading modA removes only modA's workshop menu; modB stays intact
        modA.Revoked = true;
        StationMenuRuntime.Pump();
        var kept = Assert.Single(_store.Layers.Values);
        Assert.Equal(npcB.WorkshopId, kept.Workshop);
    }

    [Fact]
    public void Legacy_game_workshop_and_manual_bench_own_workshop_behave_cleanly()
    {
        // Legacy RosterBlock without OwnWorkshop keeps Fisher's workshop unchanged
        var mod = Ledger("legacy");
        var plain = (NpcHandle)Compiler.Define(mod, "plain", new NpcBlock
        {
            Name = "Fisher Clone", Body = Bodies.Fisher, Roster = new RosterBlock(),
        });
        Assert.False(plain.HasOwnWorkshop);
        Assert.Null(plain.WorkshopGuid);
        Assert.Equal(0xc4acc104u, plain.WorkshopId);
        Assert.Equal(0u, plain.WorkshopLabelTag);
        Assert.Empty(StationMenus.LayersForNpc(plain));

        // Explicit game 0x... workshop on RosterBlock works and rejects OwnWorkshop + Workshop together
        var smith = (NpcHandle)Compiler.Define(mod, "smith", new NpcBlock
        {
            Name = "Orin", Body = Bodies.Fisher, Roster = new RosterBlock { Workshop = "0x8dca2c49" },
        });
        Assert.False(smith.HasOwnWorkshop);
        Assert.Equal(0x8dca2c49u, smith.WorkshopId);
        var (_, smithLow, _) = Compiler.Lower(Ledger("legacy"), "smith", smith.Block);
        Assert.Equal("0x8dca2c49", smithLow.Json["npc"]!["roster"]!["workshop"]!.GetValue<string>());

        Assert.Throws<BlockError>(() => Compiler.Lower(Ledger("legacy"), "both", new NpcBlock
        {
            Name = "Both", Body = Bodies.Fisher, Roster = new RosterBlock { OwnWorkshop = true, Workshop = "0x8dca2c49" },
        }));
        Assert.Throws<BlockError>(() => Compiler.Lower(Ledger("legacy"), "menu-no-own", new NpcBlock
        {
            Name = "NoOwn", Body = Bodies.Fisher, Roster = new RosterBlock { Menu = new MenuBlock { Like = StationKind.Kitchen } },
        }));
        Assert.Throws<BlockError>(() => Compiler.Lower(Ledger("legacy"), "menu-both", new StationBlock
        {
            Name = "Bench", Kind = StationKind.Workbench, OwnWorkshop = true,
            Menu = new MenuBlock { Like = StationKind.Workbench, Workshop = "0xc4acc104" },
        }));

        // Manual bench with OwnWorkshop does not require Seconds; timed Forge with OwnWorkshop still requires Seconds
        var bench = Compiler.Define(mod, "bench", new StationBlock { Name = "Manual Bench", Kind = StationKind.Workbench, OwnWorkshop = true });
        Compiler.Define(mod, "plank", new ItemBlock { Name = "Plank", Recipe = new RecipeBlock { Station = bench, Needs = { ["Material_T1_Wood_Logs"] = 1 } } });
        var forge = Compiler.Define(mod, "forge", new StationBlock { Name = "Timed Forge", Kind = StationKind.Forge, OwnWorkshop = true });
        var timedErr = Assert.Throws<BlockError>(() => Compiler.Define(mod, "bar", new ItemBlock
        {
            Name = "Bar", Recipe = new RecipeBlock { Station = forge, Needs = { ["Material_T1_Wood_Logs"] = 1 } },
        }));
        Assert.Equal("recipe.seconds", timedErr.Field);
    }

    [Fact]
    public void Station_DefineForNpc_refuses_non_own_villager_and_foreign_handle()
    {
        var mod = Ledger("bakery", owner: 7);
        var plain = Compiler.Define(mod, "plain", new NpcBlock { Name = "Plain", Body = Bodies.Fisher, Roster = new RosterBlock() });
        ModContext.CurrentMod = Context("bakery", 7);
        var def = new StationMenuDefinition { Key = "k", Tabs = [Tab("t", Set("s"))] };

        Assert.Throws<ArgumentException>(() => StationMenus.DefineForNpc(plain, def));
        var fakeHandle = new BlockHandle<NpcBlock>("bakery", "fake", Guid.NewGuid(), "fake", new NpcBlock { Name = "Fake", Body = Bodies.Fisher });
        Assert.Throws<ArgumentException>(() => StationMenus.DefineForNpc(fakeHandle, def));
        Assert.Throws<ArgumentException>(() => StationMenus.LayersForNpc(fakeHandle));
    }

    [Fact]
    public void ProfessionDisplayName_follows_current_game_language_for_both_profession_and_name_fallback()
    {
        var mod = Ledger("bakery");
        var withProf = (NpcHandle)Compiler.Define(mod, "baker", new NpcBlock
        {
            Name = "Bram",
            Body = Bodies.Fisher,
            Roster = new RosterBlock
            {
                OwnWorkshop = true,
                Profession = Text(("en", "Baker"), ("de", "Bäcker")),
            },
        });
        var withoutProf = (NpcHandle)Compiler.Define(mod, "nameless", new NpcBlock
        {
            Name = "Bram",
            Names = new Dictionary<string, string> { ["de"] = "Bram der Bäcker" },
            Body = Bodies.Fisher,
            Roster = new RosterBlock { OwnWorkshop = true },
        });

        GameLanguageSource.Override = () => "de-de";
        Assert.Equal("Bäcker", withProf.ProfessionDisplayName);
        Assert.Equal(withProf.ProfessionDisplayNameIn(null), withProf.ProfessionDisplayName);
        Assert.Equal("Bram der Bäcker", withoutProf.ProfessionDisplayName);
        Assert.Equal(withoutProf.ProfessionDisplayNameIn(null), withoutProf.ProfessionDisplayName);

        GameLanguageSource.Override = () => "en-us";
        Assert.Equal("Baker", withProf.ProfessionDisplayName);
        Assert.Equal("Bram", withoutProf.ProfessionDisplayName);
    }

    [Fact]
    public void Zero_workshop_id_is_refused_and_preview_guid_is_canonicalized_lowercase()
    {
        var menuZero = Assert.Throws<BlockError>(() => Compiler.Lower(Ledger("z"), "baker", new NpcBlock
        {
            Name = "Bram", Body = Bodies.Fisher,
            Roster = new RosterBlock { OwnWorkshop = true, Menu = new MenuBlock { Workshop = "0x0" } },
        }));
        Assert.Equal("roster.menu.workshop", menuZero.Field);

        var rosterZero = Assert.Throws<BlockError>(() => Compiler.Lower(Ledger("z"), "smith", new NpcBlock
        {
            Name = "Orin", Body = Bodies.Fisher,
            Roster = new RosterBlock { Workshop = "0x00000000" },
        }));
        Assert.Equal("roster.workshop", rosterZero.Field);

        var (_, upperGuid, _) = Compiler.Lower(Ledger("z"), "upper", new NpcBlock
        {
            Name = "Upper", Body = Bodies.Fisher,
            Roster = new RosterBlock { PreviewModel = "AAAAAAAA-BBBB-4CCC-8DDD-EEEEEEEEEEEE" },
        });
        Assert.Equal("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee",
            upperGuid.Json["npc"]!["roster"]!["summonItem"]!["refs"]!["equipment.cursorModel"]!.GetValue<string>());
    }

    [Fact]
    public void Existing_villager_and_recipe_stay_byte_for_byte_identical_without_OwnWorkshop()
    {
        var mod = Ledger("existing-mod");
        var npcBlock = new NpcBlock
        {
            Name = "Tobin",
            Body = Bodies.Fisher,
            Roster = new RosterBlock { SummonTool = "Tobin's Whistle", Description = "Trades a little." },
            Vendor = new VendorBlock { Sells = { ["Material_T1_Plant_Fibre"] = Price.Of("Material_T1_Twigs", 2) } },
        };
        var (_, low, _) = Compiler.Lower(mod, "tobin", npcBlock);
        var roster = low.Json["npc"]!["roster"]!.AsObject();
        Assert.Equal("0xc4acc104", roster["workshop"]!.GetValue<string>());
        Assert.False(roster.ContainsKey("workshopLabel"));
        var refs = roster["summonItem"]!["refs"]!.AsObject();
        Assert.Single(refs);
        Assert.True(refs.ContainsKey("equipment.placedEntity"));
        Assert.False(refs.ContainsKey("equipment.cursorModel"));
        Assert.False(refs.ContainsKey("equipment.cursorSkinnedModel"));
        Assert.Null(low.Json["workshop"]);

        Compiler.Define(mod, "tobin", npcBlock);
        var recipe = Assert.Single(_sink.Recipes);
        Assert.Equal("0xc4acc104", recipe.Station);
        Assert.Null(recipe.Menu);
        Assert.Null(recipe.StationItem);
        Assert.False(recipe.NpcWorkshop);
        Assert.Null(recipe.WorkshopNameTag);
        var contentJson = NewContent.ToJson(recipe);
        Assert.False(contentJson.ContainsKey("npcWorkshop"));
        Assert.False(contentJson.ContainsKey("workshopNameTag"));
        Assert.False(contentJson.ContainsKey("menu"));
        Assert.False(contentJson.ContainsKey("stationItem"));
    }

    [Fact]
    public void Beastmaster_Titus_issue_437_crafts_glider_weapon_shield_and_armor_with_stable_ids()
    {
        // JustinRo3055's case (kiln#437): Fisher-based Beastmaster Titus with his own workshop, profession,
        // preview model, and recipes for Batwing Glider, a weapon, a shield, and armor — leaving vanilla Fisher untouched.
        var mod1 = Ledger("beastmaster-titus");
        var titus = (NpcHandle)Compiler.Define(mod1, "titus", new NpcBlock
        {
            Name = "Beastmaster Titus",
            Body = Bodies.Fisher,
            Roster = new RosterBlock
            {
                OwnWorkshop = true,
                Profession = Text(("en", "Beastmaster"), ("de", "Bestienmeister")),
                SummonTool = "Titus's Horn",
                Description = "Specialist equipment craftsman.",
                PreviewModel = "item:NPC_Townsfolk_Male_Villager_01_Blacksmith",
            },
        });
        var glider = Compiler.Define(mod1, "batwing-glider", new ItemBlock
        {
            Name = "Batwing Glider",
            Kind = ItemKind.Tool,
            Tool = new ToolBlock { Harvests = ToolClass.Glider },
            Recipe = new RecipeBlock { Station = titus, Needs = { ["Material_T1_Plant_Fibre"] = 4 } },
        });
        var blade = Compiler.Define(mod1, "beastfang-blade", new WeaponBlock
        {
            Name = "Beastfang Blade",
            Class = WeaponClass.Sword,
            Recipe = new RecipeBlock { Station = "titus", Needs = { ["Material_T1_Metal_Scraps"] = 3 } },
        });
        var shield = Compiler.Define(mod1, "titus-buckler", new WeaponBlock
        {
            Name = "Titus Buckler",
            Class = WeaponClass.Shield,
            Recipe = new RecipeBlock { Station = titus, Needs = { ["Material_T1_Wood_Logs"] = 3 } },
        });
        var armor = Compiler.Define(mod1, "beastmaster-mantle", new ArmorBlock
        {
            Name = "Beastmaster Mantle",
            Slot = ArmorSlot.Chest,
            Recipe = new RecipeBlock { Station = titus, Needs = { ["Material_T1_Plant_Fibre"] = 5 } },
        });

        // Deterministic workshop id: independent fresh compile (e.g. another machine / restart / JSON blocks) matches identically.
        var jsonNpc = JsonSerializer.Deserialize<NpcBlock>("""
            {
              "name": "Beastmaster Titus",
              "body": "fisher",
              "roster": {
                "ownWorkshop": true,
                "profession": { "en": "Beastmaster", "de": "Bestienmeister" },
                "summonTool": "Titus's Horn",
                "description": "Specialist equipment craftsman.",
                "previewModel": "item:NPC_Townsfolk_Male_Villager_01_Blacksmith"
              }
            }
            """, BlockJsonAccess.Options)!;
        var titusFromJson = (NpcHandle)Compiler.Define(Ledger("beastmaster-titus"), "titus", jsonNpc);
        Assert.Equal(titus.WorkshopGuid, titusFromJson.WorkshopGuid);
        Assert.Equal(titus.WorkshopId, titusFromJson.WorkshopId);
        Assert.Equal(titus.WorkshopLabelTag, titusFromJson.WorkshopLabelTag);
        Assert.NotEqual(0xc4acc104u, titus.WorkshopId);  // distinct from vanilla Fisher

        // Every equipment recipe goes to Titus's own workshop, never vanilla Fisher's (0xc4acc104).
        Assert.Equal(4, _sink.Recipes.Count);
        Assert.All(_sink.Recipes, r =>
        {
            Assert.Equal($"workshop:{titus.WorkshopGuid}", r.Station);
            Assert.NotEqual("0xc4acc104", r.Station);
            Assert.Equal("0xc4acc104", r.Menu);
            Assert.Equal("beastmaster-titus.titus.tool", r.StationItem);
            Assert.True(r.NpcWorkshop);
            Assert.Equal(titus.WorkshopLabelTag, r.WorkshopNameTag);
            Assert.Null(r.Duration);
        });

        // Upgrading from an older mod version (no OwnWorkshop, crafted at Fisher) to OwnWorkshop and back preserves
        // item GUIDs and recipe GUIDs (crafted items and unlocks are never lost across versions).
        _sink.Recipes.Clear();
        var oldMod = Ledger("beastmaster-titus");
        var oldGlider = Compiler.Define(oldMod, "batwing-glider", new ItemBlock
        {
            Name = "Batwing Glider",
            Kind = ItemKind.Tool,
            Tool = new ToolBlock { Harvests = ToolClass.Glider },
            Recipe = new RecipeBlock { Station = "0xc4acc104", Needs = { ["Material_T1_Plant_Fibre"] = 4 } },
        });
        var oldRecipe = Assert.Single(_sink.Recipes);
        Assert.Equal(glider.Guid, oldGlider.Guid);
        Assert.Equal(BlockIds.Derive("beastmaster-titus", "recipe", "batwing-glider"), oldRecipe.Guid);
        Assert.Equal(BlockIds.Derive("beastmaster-titus", "item", "beastfang-blade"), blade.Guid);
        Assert.Equal(BlockIds.Derive("beastmaster-titus", "item", "titus-buckler"), shield.Guid);
        Assert.Equal(BlockIds.Derive("beastmaster-titus", "item", "beastmaster-mantle"), armor.Guid);
    }

    [Fact]
    public void Late_DefineForNpc_after_mod_unload_answers_refused_and_stores_nothing()
    {
        var mod = Ledger("late-npc", owner: 21);
        var baker = (NpcHandle)Compiler.Define(mod, "baker", new NpcBlock
        {
            Name = "Bram", Body = Bodies.Fisher,
            Roster = new RosterBlock { OwnWorkshop = true, Profession = "Baker" },
        });
        var caller = Context("late-caller", 22);
        var answers = new List<MenuDefinitionResult>();
        Kiln.TestKit.LateCalls.LateCall(caller,
            () => answers.Add(StationMenus.DefineForNpc(baker, new StationMenuDefinition { Key = "late-menu", Tabs = [Tab("t", Set("s"))] })),
            () => (_store.Layers.Count, StationMenuStore.Generation));
        Assert.Equal(3, answers.Count);
        Assert.All(answers, a =>
        {
            Assert.False(a.Ok);
            Assert.StartsWith("Refused: ", a.Reason);
            Assert.Null(a.Registration);
        });
        Assert.Empty(_store.Layers);
    }
}

// SPDX-License-Identifier: MIT
// The world progress index through the registry views (dev.32 round 3 G3b, WorldViews.cs: ViewWorldData) gives the records the
// byte reader gives (GameDataReader, the labelled raw route): the same invented game data is laid out twice, as the game's
// bytes (WorldProgressTests' builders) and as the views answer it (a RegistryReadsFake: Kiln names, kinds, the guid: selector,
// one entry per chunk part), and both readers' records are compared field by field. Old mods' world progress keeps its values.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.QuestTests;

internal sealed class MemoryResources : IGameResources
{
    public readonly Dictionary<(Guid, uint, uint), byte[]> Data = [];
    public bool Available => true;
    public AssetKey[] List(uint type) => [.. Data.Keys.Where(k => k.Item2 == type).Select(k => new AssetKey(k.Item1, k.Item2, k.Item3))];
    public byte[]? Read(AssetKey key) => Data.TryGetValue((key.Guid, key.Type, key.Part), out var b) ? b : null;
}

[Collection("Flame service")]   // RegistryReads.Override is static: one test at a time with FlameLimitsTests
public sealed class WorldViewsTests : IDisposable
{
    private readonly RegistryReadsFake _views = new();
    private readonly MemoryResources _bytes = new();
    private static readonly string[] Contexts = ["invalid", "interact", "kill", "toggle", "range", "miningNode"];
    private static readonly string[] DataTypes = ["extern", "simpleBool", "simpleCount", "simpleFlag"];
    private static readonly string[] ActionTypes = ["knowledge", "query", "inventory"];

    public WorldViewsTests() => RegistryReads.Override = _views;
    public void Dispose() => RegistryReads.Override = null;

    // ---- one invented world, as bytes and as views ----

    private sealed record T(string Name, Guid Guid, Guid? Spawns = null, Guid[]? Random = null, uint BarSeed = 0, bool Marker = false,
        (bool Scene, uint Id)? Kill = null, string[]? Extra = null)
    {
        public string Id => "game:" + Name.ToLowerInvariant();
    }

    private void AddTemplate(T t)
    {
        _bytes.Data[(t.Guid, GameLayout.TemplateType, 0)] = WorldProgressTests.Template(t.Name, t.Spawns, t.Random, t.BarSeed, t.Marker, t.Kill, t.Extra ?? []);
        _views.Named(ViewWorldData.TemplateView, $"guid:{t.Guid}", t.Id);
        var v = ViewWorldData.TemplateView;
        _views.Value(v, t.Id, "name", t.Name);
        // a LocaTag reference reads as its GUID's text: the 16 bytes the byte builder writes (a u32, then zeros)
        static string Tag(uint first)
        {
            var b = new byte[16];
            BitConverter.GetBytes(first).CopyTo(b, 0);
            return new Guid(b).ToString();
        }
        if (t.BarSeed != 0) _views.Value(v, t.Id, "components[bossHealthBar].displayName", Tag(t.BarSeed));
        if (t.Marker) _views.Value(v, t.Id, "components[mapMarker].markerId", Tag(0x1234));
        if (t.Spawns is { } s) _views.Value(v, t.Id, "components[triggerSpawner].entityTemplate", IdOf(s));
        if (t.Random is { } rs)
            _views.Value(v, t.Id, "components[randomSpawner].spawnEntries",
                new JsonArray(new JsonObject { ["entityTemplates"] = new JsonArray(rs.Select(g => (JsonNode?)IdOf(g)).ToArray()), ["weight"] = 1.0 }));
        if (t.Kill is { } k)
            _views.Value(v, t.Id, "components[knowledgeTriggerOnKill]", new JsonObject
            {
                ["$kind"] = "knowledgeTriggerOnKill", ["useSceneKnowledgeTrigger"] = k.Scene, ["unlockForGroup"] = false,
                ["knowledgeUnlockOperation.knowledgeId"] = k.Id, ["knowledgeUnlockOperation.type"] = "bool", ["knowledgeUnlockOperation.value"] = 0,
            });
        foreach (var x in t.Extra ?? [])
            _views.Value(v, t.Id, $"components[{char.ToLowerInvariant(x[0])}{x[1..]}]", new JsonObject { ["$kind"] = x });
        _views.Value(v, t.Id, "components[].$kind", new JsonArray((t.Extra ?? [])
            .Select(x => (JsonNode?)JsonValue.Create(char.ToLowerInvariant(x[0]) + x[1..])).ToArray()));
    }

    private readonly Dictionary<Guid, string> _ids = [];
    private JsonNode IdOf(Guid g) => _ids.TryGetValue(g, out var id) ? JsonValue.Create(id) : JsonValue.Create(g.ToString());

    private const string Scene = "game:sceneentitychunk_5a6b7c8d";
    private static readonly Guid SceneGuid = Guid.NewGuid();

    private void AddChunk(int part, Guid[] templates, params WorldProgressTests.E[] es)
    {
        _bytes.Data[(SceneGuid, GameLayout.SceneChunkType, (uint)part)] = WorldProgressTests.Chunk(templates, es);
        var id = part == 0 ? Scene : $"{Scene}.p{part}";
        var v = ViewWorldData.ChunkView;
        _views.Value(v, id, "templates", new JsonArray(templates.Select(g => (JsonNode?)IdOf(g)).ToArray()));
        var entities = new JsonArray();
        var entries = new JsonArray();
        var indices = new JsonArray();
        var comps = new JsonArray();
        var index = 0;
        foreach (var e in es)
        {
            var o = new JsonObject { ["templateIndex"] = e.Template };
            foreach (var (axis, val) in new[] { ("X", e.X), ("Y", e.Y), ("Z", e.Z) })
            {
                var f = (uint)(val * 65536);
                o[$"transform.position{axis}0"] = f & 0xffff;
                o[$"transform.position{axis}1"] = f >> 16;
            }
            o["transform.scale"] = 0;
            entities.Add(o);
            entries.Add(new JsonObject { ["spawnMask"] = 0, ["spawnIndexStart"] = index });
            var mine = new List<JsonObject>();
            if (e.Ops is { } ops)
            {
                var list = new JsonArray();
                for (var k = 0; k < 8; k++)
                    list.Add(k < ops.Length
                        ? new JsonObject { ["context"] = Contexts[ops[k].Ctx], ["unlockOperation.knowledgeId"] = ops[k].Id, ["unlockOperation.type"] = new[] { "bool", "counter", "flags" }[ops[k].Type], ["unlockOperation.value"] = 1 }
                        : new JsonObject { ["context"] = "invalid", ["unlockOperation.knowledgeId"] = 0, ["unlockOperation.type"] = "bool", ["unlockOperation.value"] = 0 });
                mine.Add(new JsonObject { ["$kind"] = "sceneKnowledgeTrigger", ["knowledgeUnlockOperations"] = list, ["dataCopied"] = false });
            }
            if (e.QueryId != 0)
                mine.Add(new JsonObject
                {
                    ["$kind"] = "knowledgeQuery", ["query.knowledgeOrQueryId"] = e.QueryId, ["query.compareValue"] = 1, ["query.compareOperator"] = "equals",
                    ["query.type"] = DataTypes[e.QueryType], ["query.isExplicitPlayerKnowledgeQuery"] = false,
                });
            if (e.Loot != 0) mine.Add(new JsonObject { ["$kind"] = "sceneLootNodeId", ["id"] = e.Loot });
            indices.Add(mine.Count);
            index++;
            if (mine.Count > 0)
            {
                indices.Add(comps.Count & 0xff);
                indices.Add(comps.Count >> 8);
                index += 2;
            }
            foreach (var m in mine) comps.Add(m);
        }
        _views.Value(v, id, "entities", entities).Value(v, id, "spawnData.entries", entries).Value(v, id, "spawnData.indices", indices)
              .Value(v, id, "spawnData.components", comps);
    }

    private void AddQueries(params (uint Id, string Name, (byte Type, string Name, uint Id, byte QType, bool Player)[] Actions)[] qs)
    {
        var g = Guid.NewGuid();
        _bytes.Data[(g, GameLayout.QueryDbType, 0)] = WorldProgressTests.QueryDb(qs);
        _views.Entries(ViewWorldData.QueryView, "game:gameknowledgequeryresourcedb_aacd27f0");
        _views.Value(ViewWorldData.QueryView, "game:gameknowledgequeryresourcedb_aacd27f0", "queries", new JsonArray(qs.Select(q => (JsonNode?)new JsonObject
        {
            ["name"] = q.Name, ["queryId"] = q.Id, ["queryIndex"] = 0, ["type"] = "simple", ["isPlayerQuery"] = false,
            ["actions"] = new JsonArray(q.Actions.Select(a => (JsonNode?)new JsonObject
            {
                ["type"] = ActionTypes[a.Type], ["name"] = a.Name, ["query.knowledgeOrQueryId"] = a.Id, ["query.compareValue"] = 1,
                ["query.compareOperator"] = "equals", ["query.type"] = DataTypes[a.QType], ["query.isExplicitPlayerKnowledgeQuery"] = a.Player,
            }).ToArray()),
        }).ToArray()));
    }

    private static string Text(TemplateData? t) => t is null ? "null" :
        $"{t.Guid} {t.Name} boss={t.IsBoss} chest={t.IsChest} spawns=[{string.Join(",", t.Spawns)}] bar={t.BossBarTag:x8} marker={t.MarkerTag:x8} kill={t.KillOp} scene={t.KillUsesScene}";
    private static string Text(ScenePlacement p) =>
        $"{p.Chunk}/{p.Index} {p.Template} {p.Position} [{string.Join(";", p.Triggers)}] {p.Query} {p.LootId}";
    private static string Text(QueryRecord q) => $"{q.Id} {q.Name} {q.Type} {q.Player} [{string.Join(";", q.Actions.Select(a => $"{a.Type} {a.Name} {a.Query}"))}]";

    [Fact]
    public void The_views_route_reads_the_records_the_byte_reader_reads()
    {
        var boss = new T("Enemy_Test_Boss", Guid.NewGuid(), BarSeed: 0x99, Kill: (false, 0x4242));
        var golem = new T("Enemy_Test_Golem", Guid.NewGuid(), BarSeed: 7, Kill: (true, 0));
        var spawner = new T("Spawnpoint_Test_Golem", Guid.NewGuid(), Spawns: golem.Guid, Kill: (true, 0));
        var random = new T("Random_Test", Guid.NewGuid(), Random: [Guid.NewGuid(), boss.Guid]);
        var chest = new T("LootChest_Test", Guid.NewGuid(), Marker: true, Extra: ["RandomLootContainer", "InventoryEmptyState"]);
        var marker = new T("MapMarker_Tower_Testvale_FastTravel", Guid.NewGuid(), Marker: true);
        var plain = new T("Props_Test", Guid.NewGuid());
        T[] all = [boss, golem, spawner, random, chest, marker, plain];
        foreach (var t in all) _ids[t.Guid] = t.Id;
        foreach (var t in all) AddTemplate(t);
        AddQueries((0x9001, "Spire_Testvale_Unlock", [(0, "Testvale_FastTravelUnlocked_World", 0x5001, 1, false), (1, "Other", 0x5002, 0, true)]),
                   (0x9002, "Shrine_Test", [(0, "grassland_flameshrine_01", 0x5003, 2, false)]));
        // chunk 0 and the global chunk (part 4: a 2 x 2 grid); positions past 32768 m (the 16.16 halves' sign, as the byte reader computes it)
        AddChunk(0, [spawner.Guid, chest.Guid, plain.Guid, Guid.NewGuid()],
            new(0, 10.5, 20.25, 30.125), new(1, 40000.75, 5, 6, Loot: 0x77), new(2, 1, 2, 3, Ops: [(1, 0x9100, 0), (2, 0x9101, 1)], QueryId: 0x9002, QueryType: 3),
            new(3, 7, 8, 9, Loot: 0x78));
        AddChunk(4, [marker.Guid, boss.Guid], new(0, 100, 200, 300, QueryId: 0x9001), new(1, 33000.5, 1, 1));
        for (var p = 1; p <= 3; p++) AddChunk(p, [plain.Guid], new WorldProgressTests.E(0, p, p, p));
        _views.Entries(ViewWorldData.ChunkView, Scene, $"{Scene}.p1", $"{Scene}.p2", $"{Scene}.p3", $"{Scene}.p4");

        var raw = new RawWorldData(_bytes);
        var views = new ViewWorldData(_bytes);

        Assert.Equal(raw.Queries().Select(Text), views.Queries().Select(Text));
        Assert.Equal(raw.Templates().Order(), views.Templates().Order());
        foreach (var t in all)
            Assert.Equal(Text(raw.Template(t.Guid)), Text(views.Template(t.Guid)));
        Assert.True(views.Template(boss.Guid)!.IsBoss && views.Template(chest.Guid)!.IsChest && !views.Template(plain.Guid)!.IsBoss);
        Assert.Equal([golem.Guid], views.Template(spawner.Guid)!.Spawns);
        var rs = raw.Scene()!;
        var vs = views.Scene()!;
        Assert.Equal((rs.Width, rs.Global), (vs.Width, vs.Global));
        Assert.Equal(Scene, vs.ViewId);
        for (var part = 0; part <= 4; part++)
            foreach (var (all2, loot) in new[] { (false, false), (true, false), (false, true) })
                Assert.Equal(raw.Chunk(rs, part, all2, null, loot).Placements.Select(Text), views.Chunk(vs, part, all2, null, loot).Placements.Select(Text));
        var far = views.Chunk(vs, 0, true, null, false).Placements[1];
        Assert.Equal(raw.Chunk(rs, 0, true, null, false).Placements[1].Position, far.Position);   // the same position, sign and all
        Assert.Equal(0x77u, far.LootId);
    }

    // The asker's case (since 1.0): the pearl clams, fishing spots, lore notes and secret doors near a place. A server reads the
    // shipped world through the registry views (component names), a player's game through the byte reader (component hashes):
    // both give the same things, nearest first, and nothing that only looks like one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Clams_fishing_spots_lore_notes_and_secret_doors_near_a_place(bool server)
    {
        string[] loot = ["RandomLootContainer", "InventoryEmptyState"];
        var clam = new T("LootChest_Random_shell", Guid.NewGuid(), Extra: loot);
        var spot = new T("_FishingLocation_Generic_MoreFish", Guid.NewGuid(), Extra: ["FishingSpot"]);
        var note = new T("LoreText_Springlands_01", Guid.NewGuid(), Extra: ["LoreReading"]);
        var door = new T("Door_Secret_Stone01", Guid.NewGuid(), Extra: ["InteractionToggle", "ServerToggleState"]);
        var chest = new T("LootChest_Test", Guid.NewGuid(), Extra: loot);
        var shelf = new T("Base_Shelf_Secret_01_Fake", Guid.NewGuid(), Extra: ["ModelComponent"]);
        var lever = new T("Lever_Stone01", Guid.NewGuid(), Extra: ["InteractionToggle", "ServerToggleState"]);
        T[] all = [clam, spot, note, door, chest, shelf, lever];
        foreach (var t in all) _ids[t.Guid] = t.Id;
        foreach (var t in all) AddTemplate(t);
        AddQueries((0x9001, "Query_Test", [(0, "knowledge_test", 0x5001, 1, false)]));
        Guid[] guids = [.. all.Select(t => t.Guid)];
        AddChunk(0, guids,
            new(0, 130, 5, 100), new(0, 105, 5, 100),                          // two clams, the nearer one second
            new(1, 100, 2, 120), new(2, 90, 12, 100), new(3, 100, 15, 90),
            new(4, 101, 5, 100, Loot: 0x77), new(5, 100, 15, 91), new(6, 100, 15, 92),   // a chest, a shelf that only looks secret, a lever
            new(1, 240, 2, 240));                                              // a spot too far away, though in the same chunk
        AddChunk(1, guids, new(0, 400, 5, 100), new(1, 400, 2, 100), new(2, 400, 12, 100), new(3, 400, 15, 100));
        for (var p = 2; p <= 4; p++) AddChunk(p, [lever.Guid], new WorldProgressTests.E(0, p, p, p));
        _views.Entries(ViewWorldData.ChunkView, Scene, $"{Scene}.p1", $"{Scene}.p2", $"{Scene}.p3", $"{Scene}.p4");

        WorldIndex.Reset();
        try
        {
            WorldIndex.Source = _bytes;
            WorldIndex.Data = server ? new ViewWorldData(_bytes) : new RawWorldData(_bytes);
            Assert.True(WorldIndex.Wait(bosses: true, TimeSpan.FromSeconds(30)));
            Assert.True(WorldFinds.WhenReady(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult());
            var here = new WorldPosition(100, 10, 100);
            string Found(WorldFindKind kind, double radius) =>
                string.Join(", ", WorldFinds.Near(here, radius, kind).Select(f => $"{f.Template} {f.Position.X:0}/{f.Position.Z:0}"));

            Assert.Equal("LootChest_Random_shell 105/100, LootChest_Random_shell 130/100", Found(WorldFindKind.PearlClams, 60));
            Assert.Equal("_FishingLocation_Generic_MoreFish 100/120", Found(WorldFindKind.FishingSpots, 60));
            Assert.Equal("LoreText_Springlands_01 90/100", Found(WorldFindKind.LoreNotes, 60));
            Assert.Equal("Door_Secret_Stone01 100/90", Found(WorldFindKind.SecretDoors, 60));
            Assert.Equal("LootChest_Test 101/100", Found(WorldFindKind.Chests, 60));
            // further out: the next chunk's too
            Assert.Equal("LootChest_Random_shell 105/100, LootChest_Random_shell 130/100, LootChest_Random_shell 400/100", Found(WorldFindKind.PearlClams, 300));
            Assert.Equal("Door_Secret_Stone01 100/90, Door_Secret_Stone01 400/100", Found(WorldFindKind.SecretDoors, 300));
            Assert.Equal(3, WorldFinds.InBox(new WorldBox(0, 0, 512, 512), WorldFindKind.FishingSpots).Count);
        }
        finally
        {
            WorldIndex.Reset();
        }
    }

    [Fact]
    public void A_template_no_view_entry_has_and_a_component_the_template_lacks_read_as_the_byte_reader_reads_them()
    {
        var lone = new T("Enemy_Lone", Guid.NewGuid(), Spawns: Guid.NewGuid());   // spawns a template that is not in the data
        _ids[lone.Guid] = lone.Id;
        AddTemplate(lone);
        var views = new ViewWorldData(_bytes);
        var t = views.Template(lone.Guid)!;
        Assert.False(t.IsBoss);
        Assert.Equal(0u, t.BossBarTag);
        Assert.Single(t.Spawns);                   // a reference no entry has reads as its GUID, as the bytes hold it
        Assert.Null(views.Template(Guid.NewGuid()));   // not a template of the data
        Assert.Equal(Text(new RawWorldData(_bytes).Template(lone.Guid)), Text(t));
    }

    [Fact]
    public void A_component_whose_reference_is_none_is_there_as_the_byte_reader_counts_it()
    {
        // review of G3b: a boss health bar with no display name (an all-zero LocaTag reference) and a map marker with no id: the
        // template holds the components, so the byte reader counts them (a boss, tag 0); the views read such a reference as null
        // ("none"), the read answers all the same: the component is there
        var nameless = new T("Enemy_Test_Nameless", Guid.NewGuid(), Extra: ["BossHealthBar", "MapMarker"]);
        _ids[nameless.Guid] = nameless.Id;
        AddTemplate(nameless);
        _views.Value(ViewWorldData.TemplateView, nameless.Id, "components[bossHealthBar].displayName", null)
              .Value(ViewWorldData.TemplateView, nameless.Id, "components[mapMarker].markerId", null);
        var raw = new RawWorldData(_bytes).Template(nameless.Guid)!;
        var views = new ViewWorldData(_bytes).Template(nameless.Guid)!;

        Assert.True(raw.IsBoss);
        Assert.Equal(Text(raw), Text(views));
        Assert.Equal(raw.Components.Order(), views.Components.Order());
        Assert.Single(WorldCatalogBuilder.BossPlacers([views]));   // the boss list finds it, as from the bytes
    }

    // kindred-api (0.2.0-dev.32.17): a map location's components (location, knowledgeTriggerRange) read through the views as the
    // byte reader reads them; a build whose view refuses the kind for every template leaves every map location unread (a reason),
    // never "not one".
    [Fact]
    public void A_map_location_reads_through_the_views_as_the_byte_reader_reads_it_and_a_kind_no_template_reads_is_unread()
    {
        var label = new T("8kMapLabel_Test_Lake", Guid.NewGuid(), Extra: ["Location", "KnowledgeTriggerRange"]);
        var area = new T("MapMarker_Test_HintArea", Guid.NewGuid(), Marker: true, Extra: ["KnowledgeTriggerRange"]);
        var plain = new T("Props_Test", Guid.NewGuid());
        T[] all = [label, area, plain];
        foreach (var t in all) _ids[t.Guid] = t.Id;
        foreach (var t in all) AddTemplate(t);
        var raw = new RawWorldData(_bytes);
        var views = new ViewWorldData(_bytes);
        foreach (var t in all)
        {
            Assert.Equal(raw.Template(t.Guid)!.IsMapLocation, views.Template(t.Guid)!.IsMapLocation);
            Assert.Equal(raw.Template(t.Guid)!.Components.Order(), views.Template(t.Guid)!.Components.Order());
            Assert.Null(views.Template(t.Guid)!.MapLocationUnread);
        }
        Assert.True(views.Template(label.Guid)!.IsMapLocation);
        Assert.False(views.Template(area.Guid)!.IsMapLocation);
        // The view emits null for an empty variant slot: a known absence, not a failed read.
        _views.Value(ViewWorldData.TemplateView, label.Id, "components[].$kind", new JsonArray(null, "location", "knowledgeTriggerRange"));
        Assert.True(views.Template(label.Guid)!.IsMapLocation);
        Assert.Null(views.Template(label.Guid)!.MapLocationUnread);

        _views.RefuseField(ViewWorldData.TemplateView, "components[].$kind",
            "template.components[].$kind: the game holds a kind of value Kiln has no name for on this build");
        var refused = new ViewWorldData(_bytes).Template(label.Guid)!;
        Assert.False(refused.IsMapLocation);
        Assert.Contains("no name for", refused.MapLocationUnread);
        Assert.Equal(raw.Template(label.Guid)!.Name, refused.Name);   // the rest reads as before
    }

    [Fact]
    public void A_single_templates_unread_components_do_not_look_like_a_known_absence()
    {
        var good = new T("8kMapLabel_Good", Guid.NewGuid(), Extra: ["Location", "KnowledgeTriggerRange"]);
        var bad = new T("8kMapLabel_Unread", Guid.NewGuid(), Extra: ["Location", "KnowledgeTriggerRange"]);
        foreach (var t in new[] { good, bad }) { _ids[t.Guid] = t.Id; AddTemplate(t); }
        _views.Refuse(ViewWorldData.TemplateView, bad.Id, "components[location]", RegistryReads.Unavailable, "components did not read");
        _views.Refuse(ViewWorldData.TemplateView, bad.Id, "components[].$kind", RegistryReads.Unavailable, "components did not read");
        var templates = new ViewWorldData(_bytes).Templates([good.Guid, bad.Guid]);
        Assert.True(templates[good.Guid]!.IsMapLocation);
        Assert.Null(templates[good.Guid]!.MapLocationUnread);
        Assert.False(templates[bad.Guid]!.IsMapLocation);
        Assert.NotNull(templates[bad.Guid]!.MapLocationUnread);
        Assert.Equal(bad.Name, templates[bad.Guid]!.Name);  // unrelated fields keep reading
        var global = new[]
        {
            new ScenePlacement(0, 0, good.Guid, new WorldPosition(0, 0, 0), [new TriggerOp(TriggerOp.Range, 0x100, 0, 1)], null, 0),
            new ScenePlacement(0, 1, bad.Guid, new WorldPosition(1, 0, 0), [new TriggerOp(TriggerOp.Range, 0x101, 0, 1)], null, 0),
        };
        Assert.Null(WorldCatalogBuilder.Discoveries(global, g => templates[g], out _));
    }

    // fix-views-perf: INT3b's lab read the bosses in 31.6 s on the views route (0.33 s on the byte reader), one kiln.registry.view
    // call per field (~110k). A world the server's size (12,269 templates, a scene of 1,601 chunk parts) gives the byte reader's
    // records through the views in a few thousand calls: the GUID map one, the templates 2,048 a call, a chunk part one (two when it
    // has spawn components the index reads).
    [Fact]
    public void A_world_the_size_of_the_servers_reads_through_the_views_in_batches_with_the_byte_readers_records()
    {
        const int templates = 12269, parts = 1601;
        var all = new List<T>(templates);
        for (var i = 0; i < templates; i++)
        {
            var g = new Guid(i, 0x77, 0x77, 1, 2, 3, 4, 5, 6, 7, 8);
            all.Add((i % 97) switch
            {
                0 => new T($"Enemy_Bench_Boss_{i}", g, BarSeed: (uint)i + 1, Kill: (false, 0x4000u + (uint)i)),
                1 => new T($"Spawnpoint_Bench_{i}", g, Spawns: all[i - 1].Guid),
                2 => new T($"Random_Bench_{i}", g, Random: [all[i - 2].Guid, Guid.NewGuid()]),
                3 => new T($"LootChest_Bench_{i}", g, Marker: true, Extra: ["RandomLootContainer", "InventoryEmptyState"]),
                _ => new T($"Props_Bench_{i}", g),
            });
        }
        foreach (var t in all) _ids[t.Guid] = t.Id;
        foreach (var t in all) AddTemplate(t);
        var names = new List<string>(parts);
        for (var p = 0; p < parts; p++)
        {
            var ts = new[] { all[p * 7 % templates].Guid, all[p % 97 == 0 ? p : 0].Guid, all[(p * 13 + 1) % templates].Guid };
            AddChunk(p, ts, new(0, p, 1, 2), new(1, 3, p, 4, Ops: p % 3 == 0 ? [(2, 0x9000u + (uint)p, 0)] : null, QueryId: p % 5 == 0 ? 0x8000u + (uint)p : 0),
                new(2, 5, 6, p, Loot: p % 2 == 0 ? (uint)p + 1 : 0), new(0, 7, 8, 9));
            names.Add(p == 0 ? Scene : $"{Scene}.p{p}");
        }
        _views.Entries(ViewWorldData.ChunkView, [.. names]);
        IWorldData raw = new RawWorldData(_bytes), views = new ViewWorldData(_bytes);   // as the index reads them
        _views.Asked = 0;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var vt = views.Templates(views.Templates().ToList());
        var placers = WorldCatalogBuilder.BossPlacers(vt.Values.OfType<TemplateData>());
        var vs = views.Scene()!;
        var vc = Enumerable.Range(0, parts).Select(p => views.Chunk(vs, p, false, placers.ContainsKey, false)).ToList();
        var viewsTime = clock.Elapsed;
        var asked = _views.Asked;
        clock.Restart();
        var rt = raw.Templates(raw.Templates().ToList());
        var rs = raw.Scene()!;
        var rc = Enumerable.Range(0, parts).Select(p => raw.Chunk(rs, p, false, placers.ContainsKey, false)).ToList();
        var rawTime = clock.Elapsed;
        TestContext.Current.TestOutputHelper?.WriteLine($"views {viewsTime.TotalMilliseconds:0} ms in {asked} calls (the fake's), bytes {rawTime.TotalMilliseconds:0} ms");

        Assert.Equal(templates, vt.Count);
        foreach (var t in all) Assert.Equal(Text(rt[t.Guid]), Text(vt[t.Guid]));
        Assert.True(placers.Count > 200);
        Assert.Equal((rs.Width, rs.Global), (vs.Width, vs.Global));
        for (var p = 0; p < parts; p++) Assert.Equal(rc[p].Placements.Select(Text), vc[p].Placements.Select(Text));
        Assert.Contains(vc, c => c.Placements.Any(x => x.Triggers.Count > 0));
        Assert.Contains(vc, c => c.Placements.Any(x => x.Query is not null));
        // 1 GUID map + 6 template pages + 1 scene listing + at most 2 a chunk part (one field a call: ~118k)
        Assert.InRange(asked, 1, 1 + 6 + 1 + 2 * parts);
    }

    [Fact]
    public void A_spawn_component_the_view_cannot_read_is_left_out_on_its_own()
    {
        // fix-views-perf: the components are read one by one (the whole list's read failed with one element the view cannot read, so
        // every component of the chunk was lost)
        var plain = new T("Props_Lone", Guid.NewGuid());
        _ids[plain.Guid] = plain.Id;
        AddTemplate(plain);
        AddChunk(0, [plain.Guid], new(0, 1, 2, 3, Ops: [(2, 0x9100, 0)]), new(0, 4, 5, 6, QueryId: 0x9200));
        _views.Entries(ViewWorldData.ChunkView, Scene);
        _views.Refuse(ViewWorldData.ChunkView, Scene, "spawnData.components[0]", RegistryReads.Unavailable,
            "sceneEntityChunk[game:x].spawnData.components[0]: the game holds a value Kiln has no name for on this build");
        var views = new ViewWorldData(_bytes);
        var placements = views.Chunk(views.Scene()!, 0, false, null, false).Placements;
        var query = Assert.Single(placements);   // the trigger's component did not read; the query's did
        Assert.Equal(1, query.Index);
        Assert.Equal(0x9200u, query.Query!.Value.Id);
    }

    [Fact]
    public void A_spawn_kind_the_view_has_no_name_for_leaves_the_chunks_other_spawn_components_readable()
    {
        // Codex R2-06: the view refuses the whole kind column ("spawnData.components[].$kind") when one element is a kind it has no
        // Kiln name for, and the index then read none of the chunk's spawn components (the query beside it was lost); without the
        // column each component is read by its index, one the view cannot read left out on its own
        var plain = new T("Props_Lone", Guid.NewGuid());
        _ids[plain.Guid] = plain.Id;
        AddTemplate(plain);
        AddChunk(0, [plain.Guid], new(0, 1, 2, 3, Ops: [(2, 0x9100, 0)]), new(0, 4, 5, 6, QueryId: 0x9200));
        _views.Entries(ViewWorldData.ChunkView, Scene);
        const string unnamed = "sceneEntityChunk[game:x].spawnData.components: the game holds a kind of value Kiln has no name for on this build";
        _views.Refuse(ViewWorldData.ChunkView, Scene, "spawnData.components[].$kind", RegistryReads.Unavailable, unnamed)
              .Refuse(ViewWorldData.ChunkView, Scene, "spawnData.components[0]", RegistryReads.Unavailable, unnamed);
        var views = new ViewWorldData(_bytes);
        var query = Assert.Single(views.Chunk(views.Scene()!, 0, false, null, false).Placements);   // the trigger did not read; the query did
        Assert.Equal(1, query.Index);
        Assert.Equal(0x9200u, query.Query!.Value.Id);
        Assert.Equal(Text(new RawWorldData(_bytes).Chunk(new RawWorldData(_bytes).Scene()!, 0, false, null, false).Placements[1]), Text(query));
    }

    [Fact]
    public void The_template_map_takes_each_templates_part_0_and_leaves_out_a_guid_without_one()
    {
        // Codex R2-10: the GUID map took each GUID's first row of the view's every entry: a template whose other part the view
        // lists first was read through that part, and its part 0's id (the one references name) resolved to nothing; a GUID with
        // no part 0 was a template. The map is kiln.assets' part 0 template keys again, each the entry the view's guid: names.
        var multi = new T("Enemy_Parts", Guid.NewGuid(), BarSeed: 5);
        var spawner = new T("Spawnpoint_Parts", Guid.NewGuid(), Spawns: multi.Guid);
        foreach (var t in new[] { multi, spawner }) _ids[t.Guid] = t.Id;
        AddTemplate(multi);
        AddTemplate(spawner);
        var partOnly = Guid.NewGuid();
        var v = ViewWorldData.TemplateView;
        _bytes.Data[(multi.Guid, GameLayout.TemplateType, 1)] = WorldProgressTests.Template("Enemy_Parts");
        _bytes.Data[(partOnly, GameLayout.TemplateType, 1)] = WorldProgressTests.Template("Parts_Only");
        _views.Named(v, $"guid:{multi.Guid}", multi.Id, multi.Id + ".p1").Named(v, $"guid:{partOnly}", "game:parts_only.p1")
              .Entries(v, multi.Id + ".p1", multi.Id, spawner.Id, "game:parts_only.p1")
              .Value(v, multi.Id + ".p1", "name", "Enemy_Parts").Value(v, "game:parts_only.p1", "name", "Parts_Only");
        var raw = new RawWorldData(_bytes);
        var views = new ViewWorldData(_bytes);

        Assert.Equal(raw.Templates().Order(), views.Templates().Order());   // the two with a part 0
        Assert.Equal(Text(raw.Template(multi.Guid)), Text(views.Template(multi.Guid)));   // its part 0: the boss
        Assert.Equal([multi.Guid], views.Template(spawner.Guid)!.Spawns);   // the reference by part 0's id
        Assert.Null(views.Template(partOnly));
    }

    // kiln.registry.view's entry ceiling (65,536 a batch, every entry a batch names) in a small world: a batch that names more
    // entries than the ceiling is refused, as the view refuses it
    private sealed class Ceiling(RegistryReadsFake inner, int ceiling) : RegistryReads.IBackend
    {
        public int Refused;
        public readonly List<int> Pages = [];   // the entries of each batch answered
        public bool Status(out uint phase, out ulong generation, out uint edits) => inner.Status(out phase, out generation, out edits);
        public int Report(out string json) => inner.Report(out json);
        public bool ReportNumber(out ulong report) => inner.ReportNumber(out report);
        public int Read(string view, string id, string field, out string text) => inner.Read(view, id, field, out text);
        public int Select(string view, string selector, out string text) => inner.Select(view, selector, out text);
        public int ReadMany(string view, string request, out string text)
        {
            var rc = inner.ReadMany(view, request, out text);
            if (rc != RegistryReads.Ok || JsonNode.Parse(text)?["entries"] is not JsonArray entries) return rc;
            if (entries.Count > ceiling)
            {
                Refused++;
                text = $"{view}: a batch reads at most {ceiling} entries a call (this one names {entries.Count})";
                return RegistryReads.InvalidArgument;
            }
            Pages.Add(entries.Count);
            return rc;
        }
    }

    [Fact]
    public void A_template_map_over_the_batch_ceiling_names_each_part_0_template_by_guid_in_pages_in_asset_order()
    {
        // Codex R3-06: the GUID map's one batch of the template view's every entry is refused over the view's entry ceiling (every
        // part counted), however few of them are part 0 templates, and the map threw: the world index had no templates. Refused,
        // the map names each part 0 GUID of kiln.assets by guid: in pages under the ceiling, in kiln.assets' order.
        var multi = new T("Enemy_Parts", Guid.NewGuid(), BarSeed: 5);
        var spawner = new T("Spawnpoint_Parts", Guid.NewGuid(), Spawns: multi.Guid);
        var plain = new[] { new T("Props_A", Guid.NewGuid()), new T("Props_B", Guid.NewGuid()), new T("Props_C", Guid.NewGuid()) };
        var all = new[] { plain[0], multi, plain[1], spawner, plain[2] };   // kiln.assets' order
        foreach (var t in all) _ids[t.Guid] = t.Id;
        foreach (var t in all) AddTemplate(t);
        var partOnly = Guid.NewGuid();
        var v = ViewWorldData.TemplateView;
        _bytes.Data[(multi.Guid, GameLayout.TemplateType, 1)] = WorldProgressTests.Template("Enemy_Parts");
        _bytes.Data[(partOnly, GameLayout.TemplateType, 1)] = WorldProgressTests.Template("Parts_Only");
        _views.Named(v, $"guid:{multi.Guid}", multi.Id, multi.Id + ".p1").Named(v, $"guid:{partOnly}", "game:parts_only.p1")
              .Entries(v, [multi.Id + ".p1", .. all.Select(t => t.Id), "game:parts_only.p1"])
              .Value(v, multi.Id + ".p1", "name", "Enemy_Parts").Value(v, "game:parts_only.p1", "name", "Parts_Only");
        var gate = new Ceiling(_views, 4);   // 7 entries: every entry in one call is refused; 5 part 0 templates, 2 a page, are not
        RegistryReads.Override = gate;
        var raw = new RawWorldData(_bytes);
        var views = new ViewWorldData(_bytes, mapPage: 2);

        Assert.Equal(raw.Templates(), views.Templates());   // the five with a part 0, in kiln.assets' order
        Assert.Equal(all.Select(t => t.Guid), views.Templates());
        Assert.Equal(1, gate.Refused);
        Assert.Equal([2, 2, 1], gate.Pages);   // three guid: pages, each under the ceiling
        foreach (var t in all) Assert.Equal(Text(raw.Template(t.Guid)), Text(views.Template(t.Guid)));
        Assert.Equal([multi.Guid], views.Template(spawner.Guid)!.Spawns);   // the reference by part 0's id
        Assert.Null(views.Template(partOnly));
    }

    [Fact]
    public void A_template_catalog_over_the_batch_ceiling_with_only_later_parts_is_an_empty_template_set()
    {
        // Codex R4-07: five later parts, no part 0 template key, over a ceiling of four: the one call of every entry is refused, and
        // kiln.assets' listing (which succeeded) already says there is no template, so the map is empty, never a failed scan
        var v = ViewWorldData.TemplateView;
        var later = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var g = Guid.NewGuid();
            var id = $"game:later_{i}.p1";
            _bytes.Data[(g, GameLayout.TemplateType, 1)] = WorldProgressTests.Template($"Later_{i}");
            _views.Named(v, $"guid:{g}", id).Value(v, id, "name", $"Later_{i}");
            later.Add(id);
        }
        _views.Entries(v, [.. later]);
        var gate = new Ceiling(_views, 4);
        RegistryReads.Override = gate;
        var raw = new RawWorldData(_bytes);
        var views = new ViewWorldData(_bytes, mapPage: 2);

        Assert.Empty(raw.Templates());
        Assert.Empty(views.Templates());   // no exception: the template set is empty
        Assert.Equal(1, gate.Refused);
        Assert.Empty(gate.Pages);          // no guid: page asked
        Assert.Null(views.Template(Guid.NewGuid()));
    }

    [Fact]
    public void Without_a_registry_the_index_takes_the_labelled_byte_route_and_a_server_with_open_views_the_views()
    {
        Assert.True(ViewWorldData.Open(out _, out var registry) is false && registry);   // a registry whose views have no query db yet
        RegistryReads.Override = null;
        Assert.False(ViewWorldData.Open(out var why, out registry));
        Assert.False(registry);                   // a host test has no kiln.registry: the byte route, labelled
        RegistryReads.Override = _views;
        AddQueries((1, "Q", []));
        Assert.True(ViewWorldData.Open(out _, out _));
    }
}

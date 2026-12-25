// SPDX-License-Identifier: MIT
// The per-build alias tables (sigdb/typealias, tools/typegen/aliases.py; docs/kiln/typegen.md §7) in the Kiln.Game
// variants the test project builds from the committed dumps, as tools/typegen/build-game.sh builds them per verified
// build. Game svn 1313305 (server 27054986, clients 27054636 and 27063612) moved a live pickup's item out of
// keen::ecs::PickupItem into the per-entity DynamicRuntimePickupItem.data; mods built against the SDK's Kiln.Game (the
// default dump, server 26430253) read Ecs.PickupItem.itemId, rarity and pickupAmount, and were refused there
// (Kiln Auto Loot 0.2.17: "Kiln.Ecs+PickupItem.itemId (Ecs.HashKey32) is gone in this Kiln.Game (client 20f1d447)").
// The fixture mod (Fixtures/compat/PickupMod) is compiled against the default Kiln.Game and loaded, in a load context of
// its own, next to each variant.
using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Game.Tests;

[CollectionDefinition("typed alias backend", DisableParallelization = true)]
public sealed class AliasBackendCollection;

[Collection("typed alias backend")]
public unsafe class CompatAliasTests
{
    sealed class TableBackend(nint world) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => name == WorldNative.Name && minVersion <= 1 ? world : 0;
    }

    static byte* _dynamic, _template;
    static uint _templateSize;
    static int _templateCalls;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void* Component(uint entity, uint hash, uint* size)
    {
        *size = 8;
        return entity == 17 && hash == World.ComponentHash("DynamicRuntimePickupItem") ? _dynamic : null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Template(uint entity, uint hash, void* into, uint capacity, uint* size)
    {
        _templateCalls++;
        *size = 0;
        if (_template == null || entity != 17 || hash != World.ComponentHash("RuntimePickupItem")) return 2;  // KILN_ERR_NOT_FOUND
        new ReadOnlySpan<byte>(_template, (int)Math.Min(capacity, _templateSize)).CopyTo(new Span<byte>(into, (int)capacity));
        *size = _templateSize;
        return 0;
    }

    [Theory]
    [InlineData(0, 0)]              // none
    [InlineData(3, 1)]
    [InlineData(512, 1)]
    [InlineData(513, 2)]            // more than the first copy's room: asked again with all of it
    [InlineData(1 << 16, 2)]
    [InlineData((1 << 16) + 1, 1)]  // no component of the game
    public void ReadTemplateBytes_copies_all_of_a_template_value_or_answers_null(int size, int calls)
    {
        var table = (TemplateReadTable*)NativeMemory.AllocZeroed((nuint)sizeof(TemplateReadTable));
        ((WorldNative.Table*)table)->Header = new ServiceHeader { Size = (uint)sizeof(TemplateReadTable), Version = 1 };
        table->TemplateRead = &Template;
        var old = Backend.Current;
        Backend.Current = new TableBackend((nint)table);
        WorldNative.Reset();
        var value = Enumerable.Range(0, Math.Max(size, 1)).Select(i => (byte)(i * 7 + 1)).ToArray();
        try
        {
            fixed (byte* p = value)
            {
                _template = size == 0 ? null : p;
                (_templateSize, _templateCalls) = ((uint)size, 0);
                var read = World.ReadTemplateBytes(new EntityId(17), "RuntimePickupItem");
                if (size is 0 or > 1 << 16) Assert.Null(read);
                else Assert.Equal(value, read);
                Assert.Equal(Math.Max(calls, 1), _templateCalls);
                Assert.Null(World.ReadTemplateBytes(new EntityId(18), "RuntimePickupItem"));
                Assert.Null(World.ReadTemplateBytes(EntityId.None, "RuntimePickupItem"));
                Assert.True(World.HasTemplateReads);
                ((WorldNative.Table*)table)->Header.Size = 680;  // the table before 33.33: its pointer isn't taken
                Assert.Null(World.ReadTemplateBytes(new EntityId(17), "RuntimePickupItem"));
                Assert.False(World.HasTemplateReads);
            }
        }
        finally
        {
            Backend.Current = old;
            WorldNative.Reset();
            NativeMemory.Free(table);
            _template = null;
        }
    }

    [Theory]
    [InlineData("old-table", false)]
    [InlineData("null-function", false)]
    [InlineData("no-template", false)]
    [InlineData("short-template", false)]
    [InlineData("template", true)]
    [InlineData("dynamic", true)]
    public void A_required_template_fallback_must_succeed_for_TryGet_to_succeed(string scenario, bool expected)
    {
        var table = (TemplateReadTable*)NativeMemory.AllocZeroed((nuint)sizeof(TemplateReadTable));
        var world = (WorldNative.Table*)table;
        world->Header = new ServiceHeader { Size = (uint)(scenario == "old-table" ? 680 : sizeof(TemplateReadTable)), Version = 1 };
        world->Component = &Component;
        table->TemplateRead = scenario == "null-function" ? null : &Template;
        var old = Backend.Current;
        Backend.Current = new TableBackend((nint)table);
        WorldNative.Reset();
        _templateCalls = 0;
        _templateSize = scenario == "short-template" ? 7u : 8u;
        try
        {
            var dynamic = scenario == "dynamic" ? NewPickup() : new byte[8];
            var template = NewPickup();
            fixed (byte* dp = dynamic, tp = template)
            {
                _dynamic = dp;
                _template = scenario == "no-template" ? null : tp;
                var read = With("dump-server-d6037fd60049", (game, mod) =>
                {
                    // Layouts are tested independently. Seed this isolated variant's first-use cache so this test
                    // exercises the actual Ecs.TryGet + World read path with only a fake kiln.world table.
                    var support = game.GetType("Kiln.EcsSupport", throwOnError: true)!;
                    var cache = (System.Collections.IDictionary)support.GetField("_why", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
                    cache[game.GetType("Kiln.Ecs+PickupItem", throwOnError: true)!] = null;
                    return Call(mod, "TryGet", []);
                });
                Assert.Equal(expected ? "True " + Expected : "False itemId=0 rarity=Common amount=0", read);
                Assert.Equal(scenario is "old-table" or "null-function" or "dynamic" ? 0 : 1, _templateCalls);
            }
        }
        finally
        {
            Backend.Current = old;
            WorldNative.Reset();
            NativeMemory.Free(table);
            _dynamic = _template = null;
        }
    }

    // The variants of the builds of game svn 1313305 and of the reference build (server 26430253, the default dump).
    public static TheoryData<string, string> NewBuilds() => new()
    {
        { "dump-server-d6037fd60049", "server d6037fd6" },  // server 27054986
        { "dump-client-9dc2f50dbc4e", "client 9dc2f50d" },  // client 27054636
        { "dump-client-20f1d447dffb", "client 20f1d447" },  // client 27063612
    };

    const string Reference = "dump-server-f0d824be7fcd";

    sealed class VariantContext(string gameDll) : AssemblyLoadContext("compat-" + Path.GetFileName(Path.GetDirectoryName(gameDll)), isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) =>
            name.Name == "Kiln.Game" ? LoadFromAssemblyPath(gameDll) : null;
    }

    static string ModDll => GenRepo.Built("compat", "PickupMod", "PickupMod.dll");

    static T With<T>(string variant, Func<Assembly, Assembly, T> body)
    {
        var gameDll = GenRepo.Built("variants", variant, "Kiln.Game.dll");
        var ctx = new VariantContext(gameDll);
        try
        {
            var game = ctx.LoadFromAssemblyName(new AssemblyName("Kiln.Game"));
            return body(game, ctx.LoadFromAssemblyPath(ModDll));
        }
        finally { ctx.Unload(); }
    }

    static (bool Ok, string? Reason) Check(Assembly game, string stamp)
    {
        var check = game.GetType("Kiln.GameLayoutStamps", throwOnError: true)!
            .GetMethod("Check", BindingFlags.Public | BindingFlags.Static, [typeof(string), typeof(string).MakeByRefType()])!;
        var args = new object?[] { stamp, null };
        return ((bool)check.Invoke(null, args)!, (string?)args[1]);
    }

    static string Call(Assembly mod, string method, byte[] buffer)
    {
        var m = mod.GetType("PickupMod.Probe", throwOnError: true)!.GetMethod(method)!;
        try { return (string)m.Invoke(null, [buffer])!; }
        catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
    }

    /// <summary>The fixture mod's stamp, made by the SDK task against the Kiln.Game it was compiled against.</summary>
    static string ModStamp()
    {
        var dir = Stamps.NewDir();
        var (ok, engine, task) = Stamps.Run(ModDll, GenRepo.GameAssembly.Location, dir);
        Assert.True(ok, string.Join("\n", engine.Errors.Select(e => e.Message)));
        return File.ReadAllText(task.StampFile!);
    }

    /// <summary>The stamp with one more field of Kiln.Ecs+PickupItem (a member the fixture does not use).</summary>
    static string WithField(string stamp, string field, string type)
    {
        var j = JsonNode.Parse(stamp)!;
        j["types"]!["Kiln.Ecs+PickupItem"]!["fields"]![field] = type;
        return j.ToJsonString();
    }

    // Wood logs (item 722268629), level 7, rarity Rare (2), 5 of them: as DynamicRuntimePickupItem holds them on the new
    // builds (PickupItemData: itemId +0, level u8 +4, rarity +5, pickupAmount u16 +6) and as PickupItem held them before
    // (itemId +0, item reference +4, level u32 +20, rarity +24, pickupAmount u16 +26).
    static byte[] NewPickup()
    {
        var b = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(b, 722268629);
        b[4] = 7;
        b[5] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), 5);
        return b;
    }

    static byte[] OldPickup()
    {
        var b = new byte[28];
        BinaryPrimitives.WriteUInt32LittleEndian(b, 722268629);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20), 7);
        b[24] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(26), 5);
        return b;
    }

    const string Expected = "itemId=722268629 rarity=Rare amount=5";

    [Theory]
    [MemberData(nameof(NewBuilds))]
    public void An_old_dump_mod_reading_PickupItem_binds_on_the_new_build_and_reads_its_pickup(string variant, string build)
    {
        var stamp = ModStamp();
        var (ok, reason, read, target) = With(variant, (game, mod) =>
        {
            var (ok, reason) = Check(game, stamp);
            return (ok, reason, Call(mod, "Read", NewPickup()), Call(mod, "Target", []));
        });
        Assert.True(ok, $"{build}: {reason}");
        Assert.Equal(Expected, read);
        // typed access (Ecs.TryGet / Has / All, World.Write) goes to the component the build keeps the pickup in
        Assert.Equal("DynamicRuntimePickupItem 8 keen::ecs::DynamicRuntimePickupItem", target);
    }

    [Fact]
    public void The_same_mod_on_the_reference_build_reads_PickupItem_as_before()
    {
        var stamp = ModStamp();
        var (ok, reason, read, target) = With(Reference, (game, mod) =>
        {
            var (ok, reason) = Check(game, stamp);
            return (ok, reason, Call(mod, "Read", OldPickup()), Call(mod, "Target", []));
        });
        Assert.True(ok, reason);
        Assert.Equal(Expected, read);
        Assert.Equal("PickupItem 28 keen::ecs::PickupItem", target);
    }

    [Theory]
    [MemberData(nameof(NewBuilds))]
    public void A_member_with_no_equivalent_is_refused_with_the_tables_reason(string variant, string build)
    {
        var stamp = ModStamp();
        var (item, level) = With(variant, (game, _) => (Check(game, WithField(stamp, "item", "Ecs.ObjectReference")),
                                                         Check(game, WithField(stamp, "level", "uint"))));
        Assert.False(item.Ok);
        Assert.Equal($"PickupMod.dll: Kiln.Ecs+PickupItem.item (Ecs.ObjectReference) is gone in this Kiln.Game ({build}): " +
                     "a pickup's item reference is template data on this build (keen::ecs::PickupItem.item, which no live " +
                     "entity carries): use PickupItem.itemId, or the entity's template (Spawn.Inspect(entity)?.Template)", item.Reason);
        Assert.False(level.Ok);
        Assert.StartsWith($"PickupMod.dll: Kiln.Ecs+PickupItem.level (uint) is gone in this Kiln.Game ({build}): the level is one " +
                          "byte on this build", level.Reason);
        Assert.Contains("Reflected.Component(entity, \"keen::ecs::DynamicRuntimePickupItem\")?.Get<byte>(\"data.level\")", level.Reason);
    }

    [Theory]
    [MemberData(nameof(NewBuilds))]
    public void A_removed_type_and_a_renumbered_value_are_refused_with_the_tables_reason(string variant, string build)
    {
        const string gone = """
            { "schema": 1, "assembly": "Old.dll", "mvid": "8b1f4cbe-7c41-4a52-9a3b-0d1c3f0e5a11", "layoutSet": "0",
              "types": { "Kiln.Ecs+ForceSave": { "layout": "0000000000000001", "role": "component", "attribute": null, "fields": {} } } }
            """;
        const string input = """
            { "schema": 1, "assembly": "Old.dll", "mvid": "8b1f4cbe-7c41-4a52-9a3b-0d1c3f0e5a11", "layoutSet": "0",
              "types": { "Kiln.Ecs+PlayerInputType": { "layout": "0000000000000001", "values": { "Jump": 32, "Sprint": 53 } } } }
            """;
        var (g, i) = With(variant, (game, _) => (Check(game, gone), Check(game, input)));
        Assert.False(g.Ok);
        Assert.Equal($"Old.dll: Kiln.Ecs+ForceSave is not in this Kiln.Game ({build}): the game removed keen::ecs::ForceSave in " +
                     "this build and nothing in its reflection replaces it, so no entity has it here; look it up by name before " +
                     "using it (GameTypes.Find(\"keen::ecs::ForceSave\") is null on this build)", g.Reason);
        Assert.False(i.Ok);
        Assert.StartsWith($"Old.dll: Kiln.Ecs+PlayerInputType.Sprint changed from 53 to 54 in this Kiln.Game ({build}): renumbered " +
                          "in this build (BuildingModeFlyHorizonLock inserted at 40", i.Reason);
        Assert.EndsWith("read this build's numbers by name: GameTypes.Find(\"keen::ecs::PlayerInputType\")?.EnumValues", i.Reason);
    }

    [Theory]
    [MemberData(nameof(NewBuilds))]
    public void A_template_pickup_is_read_from_its_template_and_Update_is_refused_with_the_reason(string variant, string build)
    {
        // lab dev32-tcompat-probe: a pickup placed from a template (LootPickup_Ammo_ArrowT0_Wood) holds zeros in its own
        // DynamicRuntimePickupItem; the game's pickup helper then reads the template's RuntimePickupItem, and so does
        // Ecs.TryGet<Ecs.PickupItem> on these builds (EcsAliases, generated from the table's "fallback")
        var (fallbacks, update) = With(variant, (game, _) =>
        {
            var aliases = game.GetType("Kiln.EcsAliases", throwOnError: true)!;
            var all = (System.Collections.IDictionary)aliases.GetProperty("All", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var rows = all.Keys.Cast<Type>().Select(k => $"{k.FullName} -> {all[k]}").ToList();
            var pickup = game.GetType("Kiln.Ecs+PickupItem", throwOnError: true)!;
            var why = (string?)aliases.GetMethod("UpdateWhyNot", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [pickup]);
            return (rows, why);
        });
        Assert.Equal(["Kiln.Ecs+PickupItem -> Fallback { Template = RuntimePickupItem, TemplateQn = keen::ecs::RuntimePickupItem, When = 0, WhenSize = 4 }"], fallbacks);
        Assert.Equal("Kiln.Ecs+PickupItem falls back to the entity's template value of keen::ecs::RuntimePickupItem on this game build " +
                     "where its own component holds zero, which World.Update cannot see: read it with Ecs.TryGet and write it whole with World.Write", update);
        _ = build;
    }

    [Fact]
    public void The_default_Kiln_Game_has_no_alias_and_no_fallback()
    {
        Assert.Empty(EcsAliases.All);
        Assert.Null(EcsAliases.UpdateWhyNot(typeof(Ecs.PickupItem)));
        Assert.Equal("PickupItem", Ecs.PickupItem.Name);
        Assert.DoesNotContain("\nR\t", GameLayoutStamps.Table, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(NewBuilds))]
    public void Kiln_Auto_Loots_stamp_passes_on_the_new_builds(string variant, string build)
    {
        // the stamp Kiln Auto Loot builds with (its 0.2.17 typed reads: PickupItem itemId, rarity, pickupAmount and
        // seven other types), refused by 32.8 on client 20f1d447
        var stamp = File.ReadAllText(GenRepo.Fixture("compat", "kiln-auto-loot.gametypes.json"));
        var (ok, reason) = With(variant, (game, _) => Check(game, stamp));
        Assert.True(ok, $"{build}: {reason}");
    }
}

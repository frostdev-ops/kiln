// SPDX-License-Identifier: MIT
// Data rules that hold references, the buff clones, the resource patches and Kiln's own writes: read back from the data the
// server has.
using System.Reflection;
using System.Text.Json.Nodes;
using Kiln;

namespace CopiesLabTest;

public sealed partial class CopiesLabMod
{
    private static string Json(GameDataEntry? e, string path) => e?.GetJson(path)?.ToJsonString() ?? "(no entry)";

    // one line a value: "value <what> = <json>"; drive.py judges them
    private void Value(string what, string value) => Info($"value {what} = {value}");

    private void RulesPoint()
    {
        var bench = Content.Templates.Get("Craftingstation_Carpenter_Workbench");
        foreach (var path in new[] { "Crafting.workshop", "Crafting.workshopId",
                     "ColliderResourceComponent.colliders[0].dataArray[0].materialOverride",
                     "ColliderResourceComponent.colliders[0].dataArray[0].materialFeedbackId" })
            Value($"bench.{path.Split('.')[^1]}", Json(bench, path));
        var oven = Content.Templates.Get("T3_Oven_Factory");
        Value("oven.workshop", Json(oven, "Crafting.workshop"));
        Value("oven.workshopId", Json(oven, "Crafting.workshopId"));
        Value("oven.itemRef", Json(oven, "CollisionFeedbackMaterialComponent.itemRef"));
    }

    private async Task Station()
    {
        var home = Pos(_bot);
        var bench = await Put("Craftingstation_Carpenter_Workbench", home with { X = home.X + 6 });
        await Steps(30);
        var b = World.ReadBytes(bench, "Crafting");
        Value("spawned.workshop", b is { Length: >= 20 } ? $"\"{new Guid(b.AsSpan(0, 16))}\"" : "no Crafting");
        Value("spawned.workshopId", b is { Length: >= 20 } ? BitConverter.ToUInt32(b, 16).ToString() : "no Crafting");
    }

    private const string BuffBase = "0x5f5d2f5c", BuffValue = "impactValues.0x65d4559d";
    private static readonly (string Name, Guid Guid)[] Clones =
    [
        ("a", new("c0b1e500-0000-4000-8000-00000000000a")),
        ("b", new("c0b1e500-0000-4000-8000-00000000000b")),
        ("c", new("c0b1e500-0000-4000-8000-00000000000c")),
    ];

    private void Buffs()
    {
        Value("buff.base", Json(Content.Buffs.Get(BuffBase), BuffValue));
        Value("buff.base.original", Content.Buffs.Get(BuffBase)?.Original(BuffValue).ToString() ?? "(no entry)");
        foreach (var (name, guid) in Clones) Value($"buff.{name}", Json(Content.Buffs.Get(guid), BuffValue));
        foreach (var d in Content.GameDataDefinitions().Where(d => d.Section == GameDataSection.Buffs))
            Info($"buff clone {d.Name}: {d.State} {d.Error} {string.Join(" | ", d.Warnings)}");
    }

    private async Task ApplyBuffs()
    {
        foreach (var (name, guid) in Clones)
        {
            try { await Abilities.ApplyBuff(_bot, guid, TimeSpan.FromSeconds(30)); }
            catch (Exception e) { Check(false, $"clone {name} could not be applied: {e.Message}"); continue; }
            await Steps(20);
            var has = Abilities.BuffsOf(_bot).Select(x => x.Id).ToList();
            Check(has.Contains(Abilities.IdOf(guid)), $"clone {name} applied to the bot: it has {string.Join(" ", has.Select(x => $"0x{x:x8}"))}, the clone is 0x{Abilities.IdOf(guid):x8}");
        }
    }

    private void PatchPoint()
    {
        var table = ReflectedResources.Get(new Guid("00645e44-6e5d-49f7-a153-2632a611d1f9"), "keen::ecs::DefaultInventoryResource");
        var item = ReflectedResources.Get(new Guid("001be31d-2ef3-4281-be85-66c8db2b5e35"), "keen::ItemInfo");
        void Read(string what, ReflectedResource? r, string path)
        {
            try { Value(what, r is null ? "(no resource)" : $"{r[path]}"); }
            catch (Exception e) { Value(what, $"({e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")})"); }
        }
        Read("drop0.itemRef", table, "rootGroup.stacks[0].itemRef");
        Read("drop0.item", table, "rootGroup.stacks[0].item.value");
        Read("drop1.itemRef", table, "rootGroup.stacks[1].itemRef");
        Read("drop1.item", table, "rootGroup.stacks[1].item.value");
        Read("drop2.itemRef", table, "rootGroup.stacks[2].itemRef");
        Read("sword.sequence", item, "sequences[0].sequence");
        Read("sword.sequenceId", item, "sequences[0].sequenceId.value");
        Read("sword.perk", item, "perkReferences[0]");
        Read("sword.perkId", item, "perkIds[0].value");
        Read("model.material", ReflectedResources.Get(new Guid("9c38c7f0-fd0a-41a6-b91e-9a16287b8f59"), "keen::RenderModel"), "materials[0].material");
    }

    private void OwnPoint()
    {
        var town = Content.Templates.Get("Base_NPC_Townfolk");
        Value("town.distance", Json(town, "CheckPlayerInRange.distanceInMeter"));
        Value("town.checkRange", Json(town, "Shelter.checkRange"));
        var conflicts = (JsonNode.Parse(Assets.RegistryJson()) as JsonObject)?["conflicts"] as JsonArray;
        Value("conflicts", (conflicts?.Count ?? 0).ToString());
        foreach (var c in conflicts ?? []) Info($"conflict: {c?.ToJsonString()}");
        foreach (var n in GameTree.Definitions.Where(n => n.Owner.StartsWith("copies-lab")))
            Value("node", $"{n.Name} {n.State} index {n.Index} {n.Error}");
        var tree = Assets.ReadResource(new AssetKey(new Guid("108ac23f-a77d-4f18-bfac-acc397edaaf0"), "keen::SkillTreeResource"));
        var id = BitConverter.GetBytes(Fnv(new Guid("c0b1e500-0000-4000-8000-0000000000e1").ToByteArray()));
        Value("tree.holdsNode", (tree is not null && tree.AsSpan().IndexOf(id) >= 0).ToString());
        Value("tree.bytes", tree?.Length.ToString() ?? "none");
    }

    private static uint Fnv(byte[] bytes)
    {
        var h = 2166136261u;
        foreach (var b in bytes) h = (h ^ b) * 16777619u;
        return h;
    }

    // ---- components taken off and put back: a world program of the mod's own (kiln.programs.json "strip") ----

    private sealed class Change(EntityId entity, string component, byte[]? data)
    {
        public readonly EntityId Entity = entity;
        public readonly string Component = component;
        public readonly byte[]? Data = data;
        public volatile int Result;  // 0 waiting, 1 queued, 2 refused
    }

    private readonly System.Collections.Concurrent.ConcurrentQueue<Change> _changes = new();
    private IDisposable? _strip;

    // runs on a worker of the game once a step
    private void Strip(EcsProgramContext context)
    {
        while (_changes.TryDequeue(out var c))
        {
            try { c.Result = (c.Data is null ? context.QueueRemove(c.Entity, c.Component) : context.QueueAdd(c.Entity, c.Component, c.Data)) ? 1 : 2; }
            catch (Exception e)
            {
                Log.Info($"copies-lab: program: {c.Component} of {c.Entity}: {e.Message.ReplaceLineEndings(" ")}");
                c.Result = 2;
            }
        }
    }

    /// <summary>Takes the component off (<paramref name="data"/> null) or puts it on with these bytes.</summary>
    private async Task<bool> Component(EntityId e, string component, byte[]? data)
    {
        // bound when first needed: the program runs only once the server's world does
        if (_strip is null)
        {
            try { _strip = EcsPrograms.Bind("strip", Strip); }
            catch (Exception x)
            {
                Info($"no world program: {x.Message.ReplaceLineEndings(" ")}");
                return false;
            }
        }
        var c = new Change(e, component, data);
        _changes.Enqueue(c);
        await Until(() => c.Result != 0, 100);
        await Steps(3);  // applied at the end of a step
        return c.Result == 1;
    }

    // kiln.world's template read (internal); null where the release has none
    private static byte[]? TemplateBytes(EntityId e, string component) =>
        (byte[]?)typeof(World).GetMethod("ReadTemplateBytes", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            ?.Invoke(null, [e, component]);

    // Aggro is a template component; its per-entity half is DynamicAggro (the same component number, docs/re/world.md)
    private async Task Aggro()
    {
        var home = Pos(_bot);
        var e = await Stand(Vukah, home, 10, -6);
        static string Hex(byte[]? b) => b is null ? "none" : Convert.ToHexString(b);
        var before = TemplateBytes(e, "Aggro");
        var own = World.ReadBytes(e, "DynamicAggro");
        bool On() => World.Has(e, "DynamicAggro");
        Info($"a fresh Vukah: has DynamicAggro {On()}, {own?.Length ?? 0} B of its own; its template's Aggro {Hex(before)}");
        if (before is null || own is not { Length: > 0 }) { Check(false, "a Vukah without Aggro in its template or without DynamicAggro"); return; }

        if (!Plant("keepaggro"))
        {
            foreach (var name in new[] { "DynamicAggro", "Aggro" })
            {
                var queued = await Component(e, name, null);
                await Steps(20);
                Info($"removal by the name {name}: queued {queued}, on it afterwards {On()}");
                if (!On()) break;
            }
        }
        Check(!On(), $"Aggro is off it: {!On()}");
        var without = TemplateBytes(e, "Aggro");
        Check(without is null || without.AsSpan().SequenceEqual(before), $"while it is off, no other value is read as its template's: {Hex(without)}");

        foreach (var name in new[] { "DynamicAggro", "Aggro" })
        {
            if (On()) break;
            var queued = await Component(e, name, own);
            await Steps(20);
            Info($"putting back by the name {name}: queued {queued}, on it afterwards {On()}");
        }
        var after = TemplateBytes(e, "Aggro");
        Check(On() && after is not null && after.AsSpan().SequenceEqual(before), $"back on it, the template reads as before: {On()} {Hex(after)}");
    }

    // ---- prompts ----

    // The server takes a press up to RangeMeters + 2 m from the entity (Offers.PressReach); the game lights the prompt
    // only closer (its own range is 2 m more and it turns on 2 m under it): so the creature starts near and moves away
    private async Task Prompts()
    {
        var home = Pos(_bot);
        var (sx, sz) = (1, 0);
        EntityId e = default;
        WorldPosition At(double away) => home with { X = home.X + sx * away, Z = home.Z + sz * away };
        async Task<bool> Move(double want)
        {
            var moved = await Teleport.To(e, At(want));
            await Steps(45);
            var d = World.Exists(e) ? Pos(_bot).DistanceTo(Pos(e)) : -1;
            var ok = moved.Ok && Standing(e, At(want), home.Y) && Math.Abs(d - want) < 0.3;
            if (!ok) Info($"at {want} m that way: {Where(e, At(want), home.Y)}{(moved.Ok ? "" : $" ({moved.Reason})")}");
            return ok;
        }
        // a straight line from the bot with ground the creature stands on at all three distances
        var found = false;
        foreach (var (x, z) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
        {
            (sx, sz) = (x, z);
            e = await Put(Vukah, At(3));
            Creatures.Of(e).AiEnabled = false;  // held where it is put
            await Steps(90);
            if (Standing(e, At(3), home.Y) && await Move(5.5) && await Move(6.5) && await Move(3)) { found = true; break; }
            if (World.Exists(e)) Spawn.Destroy(e);
        }
        if (!found) { Check(false, "no flat line from the bot holds a creature at 3, 5.5 and 6.5 m"); return; }

        var handled = 0;
        var options = new OfferOptions { RangeMeters = (byte)(Plant("range") ? 5 : 4) };
        Check(Offers.TryAdd(e, null, OfferVerbs.Inspect, _ => handled++, out var why, options), $"a prompt on {e}: {why}");
        bool Lit() => Reflected.Component(e, "InteractionOfferRuntime") is { } o && o.Get<bool>("isOffered");
        Info($"lit at first: {await Until(Lit, 300)}");

        async Task Press(string what)
        {
            var d = Pos(_bot).DistanceTo(Pos(e));
            var lit = Lit();
            var o = Reflected.Component(e, "InteractionOfferRuntime");
            if (o is null) { Check(false, $"{what}: no offer on it"); return; }
            Gameplay.Inject.Interact(_bot, e, o.Get<uint>("offerId"));
            await Steps(30);
            Value($"press.{what}", $"{F(d)} {handled} {lit}");
        }

        await Press("plain");
        Check(await Move(5.5), "the creature stands at 5.5 m");
        await Press("near");
        Check(await Move(6.5), "the creature stands at 6.5 m");
        await Press("far");
        await Press("far-again");
        Offers.Remove(e);
    }
}

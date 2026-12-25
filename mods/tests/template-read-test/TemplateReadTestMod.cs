// SPDX-License-Identifier: MIT
// Lab only, on a dedicated server without players. Lines "template-read-test: PASS|FAIL|INFO <text>", then "END".
// What the game's memory holds where its GetTemplateComponent reads, for ripe hazelnut bushes a step after their spawn
// and for every entity of the world, beside what kiln.world's template read answers. The pointers are read with
// ReadProcessMemory, which answers false where a plain read ends the process. The last part reads as Kiln's own code
// does (World.ReadTemplateBytes): on a Kiln without the repair that ends the server.
// The offsets are those of server build 27410843 (docs/re/creatures.md "Template slot layout"); another build is refused.
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;

namespace TemplateReadTest;

public sealed class TemplateReadTestMod : Mod
{
    private const string Hazel = "e54941af-0160-4114-be4a-09c07f29888c", Coffee = "f4d85a6e-d494-4ab5-9db8-2df115cfc8ee";
    private const long Storage = 0xe195c0;                 // world + : the storage; its first word is the registry
    private static readonly WorldPosition Ground = new(3845.25, 768, 1479.75);

    private static unsafe byte* _table;                    // KilnWorldApi
    private static unsafe delegate* unmanaged[Cdecl]<uint, uint, uint*, void*> _template;
    private int _bad;

    [DllImport("kernel32", SetLastError = true)]
    private static extern unsafe int ReadProcessMemory(nint process, nint from, void* to, nuint size, out nuint read);

    private static unsafe bool Read(nint from, void* to, int size) =>
        from != 0 && ReadProcessMemory(-1, from, to, (nuint)size, out var n) != 0 && n == (nuint)size;

    public override void OnLoad()
    {
        if (Mods.Side == ModSide.Server) _ = Guarded();
    }

    private async Task Guarded()
    {
        _log = Context.Log.Info;
        try
        {
            var sw = Stopwatch.StartNew();
            while (!Spawn.WorldRunning && sw.Elapsed.TotalSeconds < 240) await Context.Scheduler.NextTick();
            await Steps(100);
            await Run();
        }
        catch (Exception x) { Check(false, x.ToString().ReplaceLineEndings(" | ")); }
        Say("END", $"{_bad} failed");
    }

    private async Task Steps(int n) { for (var i = 0; i < n; i++) await Context.Scheduler.NextTick(); }

    private static Action<string> _log = _ => { };
    private static void Say(string kind, string text) => _log($"template-read-test: {kind} {text}");

    private void Check(bool ok, string text)
    {
        if (!ok) _bad++;
        Say(ok ? "PASS" : "FAIL", text);
    }

    private static uint Hash(string name)
    {
        var h = 0x811c9dc5u;
        foreach (var c in "keen::ecs::" + name) h = (h ^ c) * 0x01000193u;
        return h;
    }

    // ---- the game's memory ----

    private static unsafe byte* World_ => (byte*)((delegate* unmanaged[Cdecl]<nint>)(*(nint*)(_table + 160)))();
    private static unsafe bool HasWorld => World_ != null;
    private static unsafe byte* Registry => *(byte**)(World_ + Storage);
    private static unsafe ulong Types => *(ulong*)(Registry + 0x10);
    private static unsafe byte* TypeInfo(int t) => *(byte**)(Registry + 8) + t * 0x100;
    private static unsafe bool PerEntity(int t) => *(nint*)(TypeInfo(t) + 0x28) != 0;    // what GetComponent's column is made for
    private static unsafe bool InTemplate(int t) => *(nint*)(TypeInfo(t) + 0x30) != 0;   // what GetTemplateComponent's column is made for

    private static unsafe string Name(int t) =>
        *(nint*)TypeInfo(t) is var p && *(ulong*)(TypeInfo(t) + 8) is > 0 and < 100 and var n ? Encoding.ASCII.GetString((byte*)p, (int)n) : "?";

    private static unsafe Dictionary<uint, nint> Records()
    {
        var map = World_ + Storage + 0x148;
        var cap = *(ulong*)(map + 0x10);
        var bits = *(ulong**)(map + 8);
        var keys = *(uint**)(map + 0x28);
        var values = *(nint**)(map + 0x40);
        Dictionary<uint, nint> all = [];
        for (var i = 0ul; i < cap; i++)
            if ((bits[i >> 6] >> (int)(i & 63) & 1) != 0) all[keys[i]] = values[i];
        return all;
    }

    private static unsafe bool Bit(byte* bits, int t) => (((ulong*)bits)[t >> 6] >> (t & 63) & 1) != 0;

    /// <summary>The template's own list of values: type and pointer.</summary>
    private static unsafe Dictionary<int, nint> Listed(byte* info)
    {
        Dictionary<int, nint> all = [];
        if (info == null) return all;
        var at = *(byte**)(info + 0x88);
        var n = *(ulong*)(info + 0x90);
        for (var i = 0ul; i < n; i++) all[*(ushort*)(at + i * 16)] = *(nint*)(at + i * 16 + 8);
        return all;
    }

    private static unsafe string TemplateName(byte* info) =>
        info == null ? "no template" : Encoding.ASCII.GetString(*(byte**)(info + 0x10), (int)Math.Min(*(ulong*)(info + 0x18), 90));

    private static unsafe int TypeOf(string name)
    {
        for (var t = 0; t < (int)Types; t++) if (*(uint*)(TypeInfo(t) + 0x20) == Hash(name)) return t;
        return -1;
    }

    // ---- the checks ----

    private async Task Run()
    {
        Table();
        if (!HasWorld) { Check(false, "kiln.world has no server world here (kiln.log says why)"); return; }
        var transform = TypeOf("CurrentTransform");
        if (Types is < 400 or > 2000 || transform < 0) { Check(false, $"this build's component registry isn't where the lab looks ({Types} types)"); return; }

        var kinds = Enumerable.Range(0, (int)Types).ToLookup(t => (PerEntity(t), InTemplate(t)));
        Say("INFO", $"{Types} component types: {kinds[(true, true)].Count()} with a per-entity part and a template part, " +
                    $"{kinds[(true, false)].Count()} per entity only, {kinds[(false, true)].Count()} template only, {kinds[(false, false)].Count()} neither");
        Directory.CreateDirectory(Context.DataDirectory);
        File.WriteAllLines(Path.Combine(Context.DataDirectory, "types.tsv"),
            Enumerable.Range(0, (int)Types).Select(t => $"{t}\t{Name(t)}\t{(PerEntity(t) ? "entity" : "-")}\t{(InTemplate(t) ? "template" : "-")}"));
        foreach (var n in new[] { "DefaultInventory", "MiningNode", "Actor", "MiningNodeKnowledge", "RandomLootOnDestroy", "Animal", "AnimalTarget",
                     "Growth", "VfxComponentResource", "VfxParametersTemplateComponent", "MovementColliderConfig", "Locomotion", "Destructible",
                     "Enemy01BehaviorState", "EnemyArsenalReference", "AnimationGraphResourceComponent2", "InteractionLock", "RuntimePickupItem",
                     "InventoryCraftingStock", "ActiveNpcState", "Name", "CurrentTransform" })
            Say("INFO", TypeOf(n) is >= 0 and var t ? $"type {n}: #{t}, {(PerEntity(t) ? "per entity" : "not per entity")}, {(InTemplate(t) ? "in templates" : "no template part")}" : $"type {n}: not in this world");

        Templates();
        await Bushes(first: true);
        await Survey();
        Speed();
        for (var round = 1; round <= 5; round++) await Bushes(first: false);
        Check(true, "World.ReadTemplateBytes on 5 x 40 fresh bushes: the server runs on");
        await Everything();
    }

    private static unsafe void Table()
    {
        var native = typeof(World).Assembly.GetType("Kiln.WorldNative")!.GetProperty("T", BindingFlags.Public | BindingFlags.Static)!;
        _table = (byte*)Pointer.Unbox(native.GetValue(null)!);
        _template = (delegate* unmanaged[Cdecl]<uint, uint, uint*, void*>)(*(nint*)(_table + 664));
    }

    /// <summary>Templates whose component set has a type with a template part that their list of values doesn't have.</summary>
    private static unsafe void Templates()
    {
        var array = *(byte**)(Registry + 0x280);
        var count = *(ulong*)(Registry + 0x288);
        Dictionary<string, int> missing = [];
        var templates = 0;
        for (var i = 0ul; i < count; i++)
        {
            var info = array + i * 0xa8;
            var listed = Listed(info);
            var any = false;
            for (var t = 0; t < (int)Types; t++)
                if (Bit(info + 0x28, t) && InTemplate(t) && !listed.ContainsKey(t)) { missing[Name(t)] = missing.GetValueOrDefault(Name(t)) + 1; any = true; }
            if (any) templates++;
        }
        Say("INFO", $"{count} templates; {templates} have only the per-entity half of a type with a template part: " +
                    string.Join(", ", missing.OrderByDescending(m => m.Value).Take(40).Select(m => $"{m.Key} {m.Value}")));
    }

    private async Task Bushes(bool first)
    {
        List<Task<EntityId>> made = [];
        for (var i = 0; i < 40; i++)
            made.Add(Spawn.Entity(Guid.Parse(i % 8 == 7 ? Coffee : Hazel), new WorldPosition(Ground.X + 3 * (i % 8), Ground.Y, Ground.Z + 3 * (i / 8)), 0,
                new SpawnOptions { Tag = "template-read", Flags = SpawnFlags.Transient }));
        var bushes = await Task.WhenAll(made);
        if (first)
        {
            await Steps(1);
            Layout(bushes);
            foreach (var steps in new[] { 0, 1, 1, 3, 20, 50 })
            {
                await Steps(steps);
                Say("INFO", $"{steps} step(s) later: Has(DefaultInventory) {bushes.Count(b => World.Has(b, "DefaultInventory"))} of {bushes.Length}; TargetOf " +
                            string.Join(", ", bushes.GroupBy(b => Harvesting.TargetOf(b).Status).Select(g => $"{g.Count()} {g.Key}")));
            }
            Layout(bushes);
        }
        else
        {
            await Steps(1);
            var read = Reader();
            var answers = 0;
            foreach (var b in bushes) if (read(b, "DefaultInventory") is not null) answers++;
            Check(answers == 0, $"World.ReadTemplateBytes(DefaultInventory) on {bushes.Length} fresh bushes: {answers} answered bytes, though no template holds that type's value");
            var nodes = bushes.Count(b => read(b, "MiningNode") is { Length: > 0 });
            Check(nodes == bushes.Length, $"World.ReadTemplateBytes(MiningNode): {nodes} of {bushes.Length} answered bytes");
        }
        foreach (var b in bushes) if (World.Exists(b)) Spawn.Destroy(b);
        await Steps(2);
    }

    /// <summary>For each bush: where the game's lookup reads for DefaultInventory, and what it finds there.</summary>
    private unsafe void Layout(EntityId[] bushes)
    {
        var t = TypeOf("DefaultInventory");
        var records = Records();
        uint size = 0;
        byte* first = stackalloc byte[24];
        int zero = 0, readable = 0, unreadable = 0, header = 0, kiln = 0;
        foreach (var b in bushes)
        {
            if (!records.TryGetValue(b.Value, out var at)) continue;
            var r = (byte*)at;
            var archetype = *(byte**)(r + 0x18);
            var chunk = *(byte**)(r + 0x20);
            var index = *(uint*)(r + 0x30);
            var column = *(ushort*)(archetype + 0x584 + 2 * t);
            var slot = chunk + column + index * 8ul;
            var value = *(nint*)slot;
            var kind = value == 0 ? "0" : Read(value, first, 24) ? "readable" : "unreadable";
            if (value == 0) zero++; else if (kind == "readable") readable++; else unreadable++;
            if (column == 0) header++;
            var answer = (nint)_template(b.Value, Hash("DefaultInventory"), &size);
            if (answer != 0) kiln++;
            if (index < 12 || kind == "readable")
                Say("INFO", $"bush {b} row {index} of chunk {(nint)chunk:x} (next {*(nint*)chunk:x}, prev {*(nint*)(chunk + 8):x}, {*(uint*)(chunk + 16)} rows): in the archetype {Bit(archetype, t)}, " +
                            $"template column at {column}, there {value:x} ({kind}{(kind == "readable" ? ": " + Convert.ToHexString(new ReadOnlySpan<byte>(first, 16)) : "")}); kiln.world answers {answer:x}");
        }
        Say("INFO", $"DefaultInventory on {bushes.Length} bushes: column 0 (the chunk's own header) for {header}; there: {zero} zero, {readable} a readable pointer to something else, {unreadable} unreadable; " +
                    $"kiln.world answered a pointer for {kiln}");
    }

    /// <summary>Every entity and every type its archetype has: what the slot of a template value holds.</summary>
    private async Task Survey()
    {
        // some of everything that moves or holds something
        foreach (var (i, n) in new[] { "Enemy_Vukah_Melee", "Enemy_Vukah_Melee", "Enemy_Scavenger_Archer", "Base_LootPickup_Generic_Gravity" }.Index())
            try { await Spawn.Entity(n, new WorldPosition(Ground.X - 6 - 3 * i, Ground.Y, Ground.Z), 0, new SpawnOptions { Tag = "template-read", Flags = SpawnFlags.Transient }); }
            catch (SpawnException x) { Say("INFO", $"{n}: {x.Message}"); }
        await Steps(50);
        Look();
    }

    private unsafe void Look()
    {
        var records = Records();
        byte* one = stackalloc byte[24];
        long same = 0, other = 0, none = 0;
        Dictionary<string, (int Zero, int Readable, int Unreadable, string On)> without = [], unlisted = [];
        Dictionary<string, int> differs = [];
        uint size = 0;
        int answered = 0, held = 0, wrong = 0;
        foreach (var (e, at) in records)
        {
            var r = (byte*)at;
            var archetype = *(byte**)(r + 0x18);
            var chunk = *(byte**)(r + 0x20);
            var info = *(byte**)(r + 0x28);
            var index = *(uint*)(r + 0x30);
            var listed = Listed(info);
            for (var t = 0; t < (int)Types; t++)
            {
                if (!Bit(archetype, t)) { if (listed.ContainsKey(t)) none++; continue; }
                var value = *(nint*)(chunk + *(ushort*)(archetype + 0x584 + 2 * t) + index * 8ul);
                var answer = (nint)_template(e, *(uint*)(TypeInfo(t) + 0x20), &size);
                if (InTemplate(t) && listed.TryGetValue(t, out var own))
                {
                    if (value == own) same++; else { other++; differs[Name(t)] = differs.GetValueOrDefault(Name(t)) + 1; }
                    if (answer == value) answered++; else wrong++;
                    continue;
                }
                if (answer != 0) held++;
                var into = InTemplate(t) ? unlisted : without;
                var c = into.GetValueOrDefault(Name(t));
                into[Name(t)] = value == 0 ? (c.Zero + 1, c.Readable, c.Unreadable, c.On ?? TemplateName(info))
                    : Read(value, one, 16) ? (c.Zero, c.Readable + 1, c.Unreadable, c.On ?? TemplateName(info)) : (c.Zero, c.Readable, c.Unreadable + 1, c.On ?? TemplateName(info));
            }
        }
        Say("INFO", $"{records.Count} entities: {same} template slots hold their template's value, {other} another ({string.Join(", ", differs.Select(d => $"{d.Key} {d.Value}"))}); {none} listed values without the bit");
        foreach (var (what, set) in new[] { ("types without a template part", without), ("types whose template lists no value", unlisted) })
        {
            Say("INFO", $"{what}: {set.Count} type(s), {set.Values.Sum(v => v.Zero)} zero, {set.Values.Sum(v => v.Readable)} readable, {set.Values.Sum(v => v.Unreadable)} unreadable");
            File.WriteAllLines(Path.Combine(Context.DataDirectory, set == without ? "without.tsv" : "unlisted.tsv"),
                set.OrderBy(s => s.Key).Select(s => $"{s.Key}\t{s.Value.Zero}\t{s.Value.Readable}\t{s.Value.Unreadable}\t{s.Value.On}"));
        }
        foreach (var (n, v) in unlisted.Take(20)) Say("INFO", $"unlisted {n}: {v.Zero} zero, {v.Readable} readable, {v.Unreadable} unreadable, first on {v.On}");
        Check(held == 0, $"kiln.world's template read answered {held} pointer(s) where the game has no template value");
        Check(wrong == 0, $"where the game has one it answered the game's own for {answered} of {answered + wrong}");
    }

    /// <summary>What one read costs, on an entity the world loaded itself: Kiln's native answer, and the copy a C# caller gets.</summary>
    private static unsafe void Speed()
    {
        var absent = TypeOf("MiningNode");
        foreach (var (e, at) in Records().OrderBy(r => r.Key))
        {
            var archetype = *(byte**)((byte*)at + 0x18);
            var t = Listed(*(byte**)((byte*)at + 0x28)).Keys.FirstOrDefault(t => Bit(archetype, t), -1);
            if (t < 0 || !Bit(archetype, TypeOf("CurrentTransform")) || Bit(archetype, absent)) continue;
            var read = Reader();
            var name = Name(t);
            Say("INFO", $"SPEED ns a call, best of 30 x 20000, entity {e}: its template's {name} {Best(e, Hash(name)):F1}, a type without a template part {Best(e, Hash("CurrentTransform")):F1}, " +
                        $"a type it doesn't have {Best(e, Hash("MiningNode")):F1}; World.ReadTemplateBytes({name}) {Copy(read, e, name):F1}, of a type it doesn't have {Copy(read, e, "MiningNode"):F1}");
            return;
        }
        Say("INFO", "SPEED: no entity to ask");
    }

    private static Func<EntityId, string, byte[]?> Reader() =>
        typeof(World).GetMethod("ReadTemplateBytes", BindingFlags.NonPublic | BindingFlags.Static)!.CreateDelegate<Func<EntityId, string, byte[]?>>();

    private static unsafe double Best(uint entity, uint hash)
    {
        uint size = 0;
        var best = double.MaxValue;
        for (var k = 0; k < 30; k++)
        {
            var from = Stopwatch.GetTimestamp();
            for (var i = 0; i < 20000; i++) _template(entity, hash, &size);
            best = Math.Min(best, Stopwatch.GetElapsedTime(from).TotalNanoseconds / 20000);
        }
        return best;
    }

    private static double Copy(Func<EntityId, string, byte[]?> read, uint entity, string name)
    {
        var best = double.MaxValue;
        for (var k = 0; k < 30; k++)
        {
            var from = Stopwatch.GetTimestamp();
            for (var i = 0; i < 20000; i++) read(new EntityId(entity), name);
            best = Math.Min(best, Stopwatch.GetElapsedTime(from).TotalNanoseconds / 20000);
        }
        return best;
    }

    /// <summary>The bytes of every type of every entity, through Kiln's own copy.</summary>
    private async Task Everything()
    {
        await Steps(1);
        var read = Reader();
        var names = Enumerable.Range(0, (int)Types).Select(Name).ToArray();
        long bytes = 0, none = 0;
        var n = 0;
        foreach (var e in Records().Keys)
        {
            foreach (var name in names) if (read(new EntityId(e), name) is { } b) bytes += b.Length; else none++;
            if (++n % 200 == 0) await Steps(1);
        }
        Check(true, $"World.ReadTemplateBytes of all {names.Length} types on {n} entities: {bytes} bytes, {none} times none; the server runs on");
    }
}

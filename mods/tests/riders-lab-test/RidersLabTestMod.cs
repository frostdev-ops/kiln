// SPDX-License-Identifier: MIT
// Lab only. /rl commands for drive.py beside this file, run by a lab bot. Each logs lines
// "riders-lab-test: PASS|FAIL|INFO|SKIP|ERROR <point> <text>" and ends with "riders-lab-test: END <point>".
//   rl ground            stands the bot on the lab's flat ground
//   rl trees             trees and rocks felled by a creature, by nobody and by the bot
//   rl bush              readings of the bushes that are gathered by hand: what they carry, before and after a blow
//   rl flight            a flying creature held at a place, following a moving place, and released in flight
//   rl arm               a sword, a shield and an attacker in front of the bot (drive.py then turns the bot to it)
//   rl blows             blockable hits of a damage kind on the guarding bot and on a creature
//   rl attacks           creatures attack the bot: how often one blow lands, and EntityHurtEvent.IsRepeat
//   rl ball once|twice   the game's Ball Lightning on a creature: how often each tick lands, without and with a hit handler
//   rl kills <n> <rounds> once|each|spread   n creatures and the world's within 80 m killed: in one step, one after
//                        another, or a few steps apart (the server ended on 12-24; this is one half of what it did)
//   rl bushes full|noitems|itemsfirst   the other half: the bushes alone (as rl bush, nothing killed first)
//   rl tpl <n>           n ripe hazelnut bushes, one read of their template's DefaultInventory each, a step and 3 s
//                        after the spawn (kiln.world's internal read, by reflection)
//   rl fresh <age> <n> mix|bushes   public harvest calls only (TargetOf, Hit, HitWith) on n nodes, <age> steps
//                        after they were spawned
//   rl land <places>     the same calls on the nodes the WORLD loads: the bot teleports into land not loaded yet and every
//                        node is asked about in the step it appears, then 1, 2, 5 and 20 steps later
//   rl pub <n>           the same bushes asked only through the public Harvesting.TargetOf, a step, 1 s and 4 s after
//   rl seat <size> <way> a ride on a creature of that size; way: end, die, own (the rider was small before) or stay
//   rl scale             the bot's size now
//   rl strike            whether a rider strikes, with and without RideSeat.GroundBlows
//   rl model set|reset   a creature's chosen model
// Words in data/plant make the mod do the wrong thing on purpose, so every check is seen to fail once.
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using Kiln;

namespace RidersLabTest;

public sealed class RidersLabTestMod : Mod
{
    private const string Tag = "riders-lab";
    private const string Flyer = "Enemy_Vulture_Hover_Roaming_Coldheights", Fighter = "Enemy_Vukah_Melee",
        MountName = "Enemy_Scavenger_ColdHeights_SnowSabertooth_Tamed";
    private const string TreeA = "01abad71-fcf7-4e09-b582-8fd1d15cd597", TreeB = "02b8af9e-9b90-469b-967c-6b097a038348",
        Rock = "10c61424-af8e-4179-8fff-6b78d5418d06", Copper = "4257b21c-0275-4e13-8f1b-6c0251b38a4d",
        Hazel = "e54941af-0160-4114-be4a-09c07f29888c", CoffeeFruit = "f4d85a6e-d494-4ab5-9db8-2df115cfc8ee",
        CoffeeBare = "b2c0486e-3e48-4b99-9d73-db586d00b29e", SkillPlant = "29eaa53e-90d7-4455-929d-152938efa950",
        Container = "110faff6-9675-4268-b7b3-58848fbd8b21";

    private IDisposable? _cmd;
    private readonly Queue<double> _wall = new();
    private HashSet<string> _plant = [];
    private string _point = "";
    private bool _busy;
    private EntityId _bot, _attacker;
    private WorldPosition _ground;
    private string GroundFile => Path.Combine(Context.DataDirectory, "ground");
    private RideSessionId _ride;
    private readonly List<EntityId> _spawned = [];

    // done before each step while set
    private ulong _press;          // PlayerInput bits the bot holds
    private ulong _pressed;        // the ones written last, to take out again
    private EntityId _guardState;  // whose Actor gets the Blocking state bit written (a guard no input can raise)
    private EntityId _unguard;     // whose written bit is taken out again
    private long _now;              // steps since the mod loaded
    // the bot's last drops of health, read from outside (no handler: that would have kiln.combat hold hits), to say
    // what killed it when the lab finds it dead
    private readonly Queue<string> _hurts = new();
    private float _lastHealth;
    private Func<int, double, bool>? _each;
    private int _eachStep;
    private TaskCompletionSource? _eachDone;

    public override void OnLoad()
    {
        if (Mods.Side != ModSide.Server) return;
        Directory.CreateDirectory(Context.DataDirectory);
        if (File.Exists(GroundFile) && File.ReadAllText(GroundFile).Split(' ') is [var x, var y, var z])
            _ground = new WorldPosition(double.Parse(x, CultureInfo.InvariantCulture), double.Parse(y, CultureInfo.InvariantCulture), double.Parse(z, CultureInfo.InvariantCulture));
        Context.Tick.Pre += Pre;
        _cmd = Commands.Register("rl", Run, CommandPermission.Everyone, usage: "<point> [arguments]", description: "riders-lab-test (lab)");
    }

    public override void OnUnload()
    {
        // planted: the mod leaves the rider with a size of its own while the ride still lasts
        if (Plant("keep-unload") && !_bot.IsNone) _ = World.SetTransformScale(_bot, Scale3.Uniform(1.3f));
        Context.Tick.Pre -= Pre;
        _cmd?.Dispose();
    }

    private void Pre(in TickInfo tick)
    {
        _now++;
        _wall.Enqueue(tick.WallDeltaMs);
        while (_wall.Count > 300) _wall.Dequeue();
        Watch();
        // the world's own creatures (fog bugs found the bot and killed it between two rides): gone while no creature's
        // blows are being counted
        if (_now % 15 == 0 && _point is "seats" or "strike" or "refell" or "blows" or "arm" && !_bot.IsNone && World.Transform(_bot) is { } here)
            foreach (var e in Wild(here.Position)) _ = Combat.Kill(e);
        if (!_bot.IsNone && (_press != 0 || _pressed != 0))
        {
            var at = Field<ulong>("PlayerInput", "fromClient.digitalInput");
            if (TryRead<ulong>(_bot, "PlayerInput", at, out var held))
            {
                World.WriteRaw(_bot, "PlayerInput", at, held & ~_pressed | _press);
                _pressed = _press;
            }
        }
        if (!_guardState.IsNone)
        {
            var at = Field<ulong>("Actor", "currentState");
            if (TryRead<ulong>(_guardState, "Actor", at, out var state))
                World.WriteRaw(_guardState, "Actor", at, state | Bit("keen::actor::StateFlag", "Blocking"));
        }
        if (!_unguard.IsNone && _unguard != _guardState)
        {
            var at = Field<ulong>("Actor", "currentState");
            if (TryRead<ulong>(_unguard, "Actor", at, out var state))
                World.WriteRaw(_unguard, "Actor", at, state & ~Bit("keen::actor::StateFlag", "Blocking"));
        }
        if (_each is not { } each) return;
        var done = _eachDone!;
        try
        {
            if (!each(_eachStep++, tick.ClockDelta / 60.0)) return;
            _each = null;
            done.SetResult();
        }
        catch (Exception x)
        {
            _each = null;
            done.SetException(x);
        }
    }

    /// <summary>Runs <paramref name="step"/> before every step (its number, the step's seconds) until it answers true.</summary>
    private Task Drive(Func<int, double, bool> step)
    {
        _eachDone = new TaskCompletionSource();
        _eachStep = 0;
        _each = step;
        return _eachDone.Task;
    }

    private void Watch()
    {
        if (_bot.IsNone || Combat.GetHealth(_bot) is not { } h) return;
        if (h.Current < _lastHealth && World.Transform(_bot) is { } t)
        {
            var by = Near(t.Position, 8).Where(e => e != _bot && Combat.GetHealth(e) is not null)
                .Select(e => $"{Spawn.Inspect(e)?.TemplateName ?? "?"} {HealthOf(e)}");
            _hurts.Enqueue($"step {_now} ({_point}): {_lastHealth} -> {h.Current} at {F(t.Position.X)} {F(t.Position.Y)} {F(t.Position.Z)}; creatures within 8 m: [{string.Join(", ", by)}]");
            while (_hurts.Count > 6) _hurts.Dequeue();
        }
        _lastHealth = h.Current;
    }

    private void SayHurts()
    {
        Say("INFO", $"the bot's last drops of health (now step {_now}):");
        foreach (var line in _hurts) Say("INFO", $"  {line}");
        _hurts.Clear();
    }

    private void Run(CommandContext c)
    {
        if (!c.Source.IsPlayer || c.Count == 0 || _busy) return;
        _bot = c.Source.Player;
        var file = Path.Combine(Context.DataDirectory, "plant");
        _plant = File.Exists(file) ? File.ReadAllText(file).Split([' ', ',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).ToHashSet() : [];
        _ = Go([.. c.Args]);
    }

    private async Task Go(string[] args)
    {
        _busy = true;
        _point = args[0];
        try
        {
            await Steps(2);
            if (PlayerStates.Is(_bot, PlayerStateId.Dead))
            {
                SayHurts();
                if (args[0] == "blows")  // drive.py turned it to the attacker before it died: that is lost
                {
                    Say("INFO", $"the bot died after it was turned to the attacker; revived: {(await Players.Revive(_bot, 1)).ToString()}; arm again");
                    return;
                }
                Say("INFO", $"the bot was dead as this began; revived: {(await Players.Revive(_bot, 1)).ToString()}");
                await Steps(100);
            }
            Combat.Heal(_bot, 100000);
            if (args[0] is "arm" or "attacks" or "damage" or "swings" or "ball") await Back(0);  // these need room: the bot back where it stood
            else if (args[0] is not ("bushes" or "tpl" or "pub" or "fresh" or "land")) await Clearing(Pos(_bot));
            switch (args[0])
            {
                case "ground": await Ground(); break;
                case "trees": await Trees(); break;
                case "refell": await Refell(); break;
                case "bush": await Bush(); break;
                case "bushes": await Bushes(args.Length > 1 ? args[1] : "full"); break;
                case "tpl": await Template(int.Parse(args[1], CultureInfo.InvariantCulture)); break;
                case "pub": await Public(int.Parse(args[1], CultureInfo.InvariantCulture)); break;
                case "fresh": await Fresh(int.Parse(args[1], CultureInfo.InvariantCulture), int.Parse(args[2], CultureInfo.InvariantCulture), args[3]); break;
                case "land": await Land(int.Parse(args[1], CultureInfo.InvariantCulture)); break;
                case "kills": await Kills(int.Parse(args[1], CultureInfo.InvariantCulture), int.Parse(args[2], CultureInfo.InvariantCulture), args[3]); break;
                case "flight": await Flight(); break;
                case "arm": await Arm(); break;
                case "blows": await Blows(); break;
                case "attacks": await Attacks(); break;
                case "damage": await Damage(); break;
                case "ball": await Ball(args.Length > 1 && args[1] == "twice" ? 2 : 1); break;
                case "seat": await Seat(float.Parse(args[1], CultureInfo.InvariantCulture), args[2]); break;
                case "scale": await Scale(); break;
                case "rides": await Rides(); break;
                case "swings": await Swings(); break;
                case "strike": await Strike(); break;
                case "model": await Model(args[1]); break;
                default: Say("ERROR", "no such command"); break;
            }
        }
        catch (Exception x)
        {
            Say("ERROR", $"the check itself broke: {x.GetType().Name}: {x.Message.ReplaceLineEndings(" ")}");
            Log.Info(x.ToString());
        }
        finally
        {
            _busy = false;
            Say("END", "");
        }
    }

    // ---- helpers ----

    private bool Plant(string word) => _plant.Contains(word);
    private void Say(string verdict, string text) => Log.Info($"riders-lab-test: {verdict} {_point} {text}".TrimEnd());
    private void Check(bool ok, string text) => Say(ok ? "PASS" : "FAIL", text);
    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    private static string Mm(double metres) => (metres * 1000).ToString("0.000", CultureInfo.InvariantCulture) + " mm";

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private async Task<bool> Until(Func<bool> met, int steps)
    {
        for (var i = 0; i < steps; i++)
        {
            if (met()) return true;
            await Context.Scheduler.NextTick();
        }
        return met();
    }

    private static WorldPosition Pos(EntityId e) => (World.Transform(e) ?? throw new InvalidOperationException($"{e} has no place")).Position;
    private static double Flat(WorldPosition a, WorldPosition b) => double.Hypot(a.X - b.X, a.Z - b.Z);
    private static double Dist(WorldPosition a, WorldPosition b) => double.Hypot(Flat(a, b), a.Y - b.Y);

    /// <summary>The terrain's height at a place: the top of the highest solid cell of the column around the bot's level,
    /// or (<paramref name="nearest"/>) the surface nearest that level, so that a ledge high above is not taken for the
    /// ground beside the bot (a mount spawned on one and the rider could not board it, 12-24).</summary>
    private static async Task<double> Floor(double x, double z, double near, bool nearest = false)
    {
        var box = Build.BoxAround(new WorldPosition(x, near, z), 0.1, 48, 0.1);
        if (!Build.TryRead(box, out var cells) || cells is not { Length: > 0 })
        {
            await Build.Load(box);
            if (!Build.TryRead(box, out cells) || cells is not { Length: > 0 }) throw new InvalidOperationException($"no terrain read at {F(x)} {F(z)}");
        }
        var layer = box.SizeX * box.SizeZ;
        double Surface(int i) => Build.CornerOf(new CellPos(box.X, box.Y + i / layer, box.Z)).Y + Build.Grid!.CellSize;
        var top = Array.FindLastIndex(cells, c => !c.IsAir);
        if (nearest)
        {
            // only surfaces with air above them and within 12 m: never a cave far below a column of rock
            top = -1;
            for (var i = 0; i + layer < cells.Length; i++)
                if (!cells[i].IsAir && cells[i + layer].IsAir && Math.Abs(Surface(i) - near) <= 12 &&
                    (top < 0 || Math.Abs(Surface(i) - near) < Math.Abs(Surface(top) - near)))
                    top = i;
        }
        if (top < 0) throw new InvalidOperationException($"no ground at {F(x)} {F(z)} (near y {F(near)})");
        if (top / layer >= box.SizeY - 2)
            throw new InvalidOperationException($"no open ground at {F(x)} {F(z)}: rock up to the top of the box (near y {F(near)})");
        return Surface(top);
    }

    /// <summary>A place on the ground beside <paramref name="home"/>: there, or a step or two from it where that
    /// column has no surface at this level (a ledge, a drop).</summary>
    private static async Task<WorldPosition> On(WorldPosition home, double dx, double dz, double lift = 0)
    {
        InvalidOperationException? none = null;
        foreach (var (ox, oz) in new[] { (0.0, 0.0), (1.0, 0.0), (-1.0, 0.0), (0.0, 1.0), (0.0, -1.0), (2.0, 2.0), (-2.0, -2.0) })
        {
            try { return new(home.X + dx + ox, await Floor(home.X + dx + ox, home.Z + dz + oz, home.Y, true) + lift, home.Z + dz + oz); }
            catch (InvalidOperationException e) { none ??= e; }
        }
        throw none!;
    }

    /// <summary>A place on the ground <paramref name="away"/> metres from <paramref name="home"/>: the first side that
    /// has open ground at that level.</summary>
    private static async Task<WorldPosition> Beside(WorldPosition home, double away)
    {
        foreach (var (x, z) in new[] { (1.0, 0.0), (-1.0, 0.0), (0.0, 1.0), (0.0, -1.0), (0.7, 0.7), (-0.7, -0.7) })
        {
            try
            {
                var at = await On(home, x * away, z * away, 0.3);
                if (Math.Abs(at.Y - home.Y) <= 3) return at;
            }
            catch (InvalidOperationException) { }
        }
        throw new InvalidOperationException($"no open ground {F(away)} m from the bot");
    }

    private async Task<EntityId> Put(string template, WorldPosition at, float yaw = 0)
    {
        var options = new SpawnOptions { Tag = Tag, Flags = SpawnFlags.Transient };
        var e = await (Guid.TryParse(template, out var id) ? Spawn.Entity(id, at, yaw, options) : Spawn.Entity(template, at, yaw, options));
        _spawned.Add(e);
        return e;
    }

    private void Clear()
    {
        foreach (var e in _spawned)
            if (World.Exists(e)) Spawn.Destroy(e);
        _spawned.Clear();
    }

    private static int Field<T>(string component, string path) where T : unmanaged
    {
        var type = GameTypes.Find(component) ?? throw new InvalidOperationException($"no reflected type {component}");
        var offset = 0;
        foreach (var part in path.Split('.'))
        {
            var field = type.Field(part) ?? throw new InvalidOperationException($"no field {component}.{path}");
            offset += field.Offset;
            type = field.Type.Resolved;
        }
        if (type.Size != Unsafe.SizeOf<T>()) throw new InvalidOperationException($"{component}.{path} has another size");
        return offset;
    }

    private static ulong Bit(string type, string name) => 1UL << (int)GameTypes.Find(type)!.EnumValues.Single(e => e.Name == name).Value;

    private static bool TryRead<T>(EntityId e, string component, int offset, out T value) where T : unmanaged
    {
        var bytes = World.ReadBytes(e, component);
        if (bytes is null || bytes.Length < offset + Unsafe.SizeOf<T>()) { value = default; return false; }
        value = Unsafe.ReadUnaligned<T>(ref bytes[offset]);
        return true;
    }

    // ---- the ground ----

    // a wild animal killed the bot in the middle of a run, and every ride after it was refused; another took a mount
    private List<EntityId> Wild(WorldPosition at) => World.Find("Actor")
        .Where(e => !Players.IsPlayer(e) && !_spawned.Contains(e) && World.Transform(e) is { } t && Flat(t.Position, at) < 80 &&
                    Combat.TryGetHealth(e, out var h) && h.Current > 0)
        .ToList();

    private async Task Clearing(WorldPosition at)
    {
        var wild = Wild(at);
        foreach (var e in wild) await Combat.Kill(e);
        if (wild.Count > 0) Say("INFO", $"{wild.Count} creature(s) of the world within 80 m killed, so that none takes the bot or a mount down");
    }

    private async Task Ground()
    {
        // a new player's waking in the spawn chamber plays first: nothing is asked of a bot in it
        await Until(() => !Acting().Contains("PodWakeup"), 450);
        var center = new WorldPosition(3845.25, 810, 1480.25);
        await Build.Load(Build.BoxAround(center, 20, 30, 20));
        var y = await Floor(center.X, center.Z, center.Y);
        var move = await Teleport.To(_bot, center with { Y = y + 0.5 }, new TeleportOptions { FindGround = true });
        var last = Pos(_bot);
        var still = 0;
        await Until(() =>
        {
            var p = Pos(_bot);
            still = Dist(p, last) < 0.01 ? still + 1 : 0;
            last = p;
            return still >= 50;
        }, 600);
        List<double> around = [];
        foreach (var dx in new[] { -15, 0, 15, 30 })
            foreach (var dz in new[] { -18, 0, 18 })
                around.Add(await Floor(last.X + dx, last.Z + dz, last.Y) - y);
        var ok = still >= 50 && Math.Abs(last.Y - y) < 2;
        _ground = last;
        File.WriteAllText(GroundFile, FormattableString.Invariant($"{last.X} {last.Y} {last.Z}"));
        await Clearing(last);
        Say(ok ? "INFO" : "ERROR", $"the bot at {F(last.X)} {F(last.Y)} {F(last.Z)}, terrain {F(y)}, still for {still} steps ({move.Ok}); " +
                                   $"ground 12 places around: {F(around.Min())} to {F(around.Max())} m from here; the bot plays [{Acting()}]");
    }

    // ---- 1: trees ----

    // the entity templates the lab's nodes drop (their ResourceNodePickupDrops in the game's data), and the pickup itself
    private static readonly HashSet<Guid> DropTemplates = new[]
    {
        "8d65121b-2a58-4140-8049-998cc6ba613d", "92ec12e5-6c22-4742-b86f-a7db2bb971fc", "bfe913b7-5cb0-4ffe-8f5d-939273d44cff",
        "9bf5aac3-6ae0-43b1-9f27-18c2f98abfca", "35f34733-b996-4017-bd9f-bba844d90dd2", "b8c05e78-1753-4bba-b907-a2c0d849c65e",
        "a56d2777-daf1-4164-90d4-b7b12749c723", "8ddaae1f-c7c3-458a-be64-27e9e50356c2",
    }.Select(Guid.Parse).ToHashSet();

    private static HashSet<EntityId> Near(WorldPosition at, double radius = 8) =>
        World.Find("CurrentTransform").Where(e => World.Transform(e) is { } t && Flat(t.Position, at) < radius).ToHashSet();

    /// <summary>What has come to be within the radius since <paramref name="before"/>: the dropped items among it, and every
    /// new entity's name.</summary>
    private static (int Drops, string Names) Made(WorldPosition at, HashSet<EntityId> before, EntityId node, double radius = 6)
    {
        var drops = 0;
        List<string> names = [];
        foreach (var e in Near(at, radius))
        {
            if (e == node || before.Contains(e)) continue;
            var i = Spawn.Inspect(e);
            var drop = World.Has(e, "PickupItem") || i?.Template is { } t && DropTemplates.Contains(t);
            if (drop) drops++;
            names.Add($"{(drop ? "*" : "")}{i?.TemplateName ?? "?"}");
        }
        return (drops, string.Join(", ", names.GroupBy(n => n).Select(g => $"{g.Count()}x {g.Key}")));
    }

    private static bool Felled(EntityId e) => !World.Exists(e) || Combat.TryGetHealth(e, out var h) && h.Current <= 0;

    private static string HealthOf(EntityId e) =>
        !World.Exists(e) ? "gone" : Combat.TryGetHealth(e, out var h) ? $"{h.Current}/{h.Max}" : "none yet";

    // kiln.world's internal template read, the one Harvest asks (a lab mod may look)
    private static readonly System.Reflection.MethodInfo? TemplateRead = typeof(World).GetMethod("ReadTemplateBytes",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

    private static string Component(EntityId e, string name)
    {
        var bytes = World.ReadBytes(e, name);
        return bytes is null ? "none" : $"{bytes.Length}B {Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 24)))}";
    }

    private bool _noItems;  // the readings leave the inventory API alone

    private string Reading(EntityId e)
    {
        if (!World.Exists(e)) return "GONE";
        var template = _point != "bushes" ? "not read" : TemplateRead is null ? "can't be asked" : TemplateRead.Invoke(null, [e, "DefaultInventory"]) is byte[] t ? $"{t.Length} bytes" : "null";
        var items = _noItems ? null : Items.Read(e);
        var setup = World.ReadBytes(e, "InventorySetup");
        var field = GameTypes.Find("InventorySetup")?.Field("isInitialized");
        var initialized = setup is null ? "no component" : field is null ? Convert.ToHexString(setup) : $"{setup[field.Value.Offset]}";
        return $"Has(DefaultInventory)={World.Has(e, "DefaultInventory")} template={template} " +
               $"inventory=[{(items is null ? "none" : $"initialized {items.Initialized}, {items.Slots.Count} slot(s), {items.Slots.Count(x => x.Count > 0)} filled")}] " +
               $"InventorySetup.isInitialized={initialized} health={HealthOf(e)} DynamicMiningNode={Component(e, "DynamicMiningNode")} " +
               $"TargetOf={Harvesting.TargetOf(e).Status}";
    }

    /// <summary>Waits <paramref name="seconds"/> of the server's own steps.</summary>
    private Task Seconds(double seconds)
    {
        double t = 0;
        return Drive((_, dt) => (t += dt) >= seconds);
    }

    /// <summary>The n-th open, level place around <paramref name="home"/>, 15 m from the others.</summary>
    private static async Task<WorldPosition> Open(WorldPosition home, int n)
    {
        var found = 0;
        for (var ring = 1; ring <= 6; ring++)
            for (var x = -ring; x <= ring; x++)
                for (var z = -ring; z <= ring; z++)
                {
                    if (Math.Max(Math.Abs(x), Math.Abs(z)) != ring) continue;
                    WorldPosition at;
                    try
                    {
                        at = await On(home, 15 * x, 15 * z);
                        var beside = await On(home, 15 * x + 1, 15 * z + 1);
                        if (Math.Abs(at.Y - home.Y) > 8 || Math.Abs(beside.Y - at.Y) > 0.6) continue;
                    }
                    catch (InvalidOperationException) { continue; }  // rock up to the top, or nothing loaded
                    if (found++ == n) return at;
                }
        throw new InvalidOperationException("no open level ground around the bot");
    }

    // The ripe hazelnut bush, the coffee tree with fruit and the bare stage: what they carry from the spawn on, before
    // and after a creature's blow, and without any blow. Readings only; the verdict is the trees point's.
    private async Task Bush()
    {
        var home = Pos(_bot);
        var creature = await Put(Fighter, await Beside(home, 3));
        await Steps(50);
        Creatures.Of(creature).AiEnabled = false;
        List<(string Name, string Strike, EntityId Node, WorldPosition At)> bushes = [];
        var row = 0;
        foreach (var (label, template) in new[] { ("ripe hazelnut", Hazel), ("coffee with fruit", CoffeeFruit), ("bare coffee", CoffeeBare) })
            foreach (var strike in new[] { "creature", "bot", "none" })
            {
                var at = await Open(home, row++);
                bushes.Add(($"{label}, blow by {strike}:", strike, await Put(template, at), at));
            }
        void Read(string when)
        {
            foreach (var b in bushes) Say("INFO", $"{b.Name} {when}: {Reading(b.Node)}");
        }
        await Steps(1);
        Read("1 step after the spawn");
        await Seconds(1);
        Read("1 s");
        await Seconds(2);
        Read("3 s, just before the blows");
        var before = bushes.Select(b => Near(b.At, 7)).ToList();
        foreach (var b in bushes)
            if (b.Strike != "none" && World.Exists(b.Node))
                Say("INFO", $"{b.Name} blow sent: {Harvesting.HitWith(b.Node, new HarvestHit { By = b.Strike == "bot" ? _bot : creature }).Status}");
        await Steps(2);
        Read("2 steps after the blows");
        await Seconds(3);
        for (var i = 0; i < bushes.Count; i++)
        {
            var b = bushes[i];
            var made = Made(b.At, before[i], b.Node, 7);
            Say("INFO", $"{b.Name} 6 s: {Reading(b.Node)}; {made.Drops} dropped item(s) [{made.Names}]");
        }
        await Seconds(6);
        foreach (var b in bushes) Say("INFO", $"{b.Name} 12 s: {(World.Exists(b.Node) ? "still in the world, health " + HealthOf(b.Node) : "GONE")}");
        var wild = World.Find("DynamicMiningNode")
            .Where(e => !_spawned.Contains(e) && Spawn.Inspect(e)?.Template is { } t && (t == Guid.Parse(Hazel) || t == Guid.Parse(CoffeeFruit)))
            .OrderBy(e => Dist(Pos(e), home)).ToList();
        if (wild.Count == 0) Say("INFO", "no wild ripe hazelnut or coffee bush is in the server's world here");
        else Say("INFO", $"{wild.Count} wild ripe bush(es); the nearest, {Spawn.Inspect(wild[0])?.TemplateName} {F(Dist(Pos(wild[0]), home))} m off: {Reading(wild[0])}");
        Clear();
    }

    // ---- the server's end of 12-24, cut in two ----

    private async Task Bushes(string how)
    {
        _noItems = how == "noitems";
        if (how == "itemsfirst")
        {
            // the game's inventory commit gets its hook here, with nothing else going on
            Say("INFO", $"items read on the bot first: {Items.Read(_bot)?.Slots.Count} slot(s)");
            await Steps(200);
        }
        await Bush();
        _noItems = false;
        Check(true, $"the bushes alone ({how}): the server still runs 12 s after nine of them were spawned and read");
    }

    /// <summary>n ripe hazelnut bushes on open ground, spawned in one step.</summary>
    private async Task<List<EntityId>> RipeBushes(int n)
    {
        var home = Pos(_bot);
        List<WorldPosition> spots = [];
        for (var i = 0; spots.Count < n && i < n * 4; i++)
        {
            try { spots.Add(await On(home, 4 + 2 * (i % 8), -14 + 2 * (i / 8), 0.1)); }
            catch (InvalidOperationException) { }  // rock up to the top
        }
        List<Task<EntityId>> made = [.. spots.Select(at => Put(Hazel, at))];
        return [.. await Task.WhenAll(made)];
    }

    private async Task Template(int n)
    {
        var bushes = await RipeBushes(n);
        Say("INFO", $"{bushes.Count} ripe bushes; DefaultInventory's reflected size {GameTypes.Find("DefaultInventory")?.Size}");
        await Steps(1);
        foreach (var when in new[] { "a step after the spawn", "3 s later" })
        {
            for (var i = 0; i < bushes.Count; i++)
            {
                var e = bushes[i];
                var has = World.Has(e, "DefaultInventory");
                Say("INFO", $"{when}: bush {i + 1} (entity {e}) Has={has}, reading its template now");
                var t = TemplateRead!.Invoke(null, [e, "DefaultInventory"]) as byte[];
                Say("INFO", $"{when}: bush {i + 1} template {(t is null ? "null" : $"{t.Length} bytes {Convert.ToHexString(t.AsSpan(0, Math.Min(t.Length, 16)))}")}");
            }
            await Seconds(3);
        }
        Check(true, $"{bushes.Count} template reads twice over, the server runs on");
        Clear();
    }

    private async Task Public(int n)
    {
        var bushes = await RipeBushes(n);
        await Steps(1);
        foreach (var (when, wait) in new[] { ("a step after the spawn", 1.0), ("1 s later", 3.0), ("4 s later", 1.0) })
        {
            Dictionary<HarvestStatus, int> answers = [];
            for (var i = 0; i < bushes.Count; i++)
            {
                Say("INFO", $"{when}: asking about bush {i + 1} (entity {bushes[i]})");
                var status = Harvesting.TargetOf(bushes[i]).Status;
                answers[status] = answers.GetValueOrDefault(status) + 1;
            }
            Say("INFO", $"{when}: TargetOf on {bushes.Count} bushes: {string.Join(", ", answers.Select(a => $"{a.Value} {a.Key}"))}");
            await Seconds(wait);
        }
        Check(true, $"Harvesting.TargetOf on {bushes.Count} fresh bushes three times over, the server runs on");
        Clear();
    }

    // ---- public harvest calls only: on fresh nodes and on nodes the world loads ----

    private static readonly (string Name, string Template)[] NodeKinds =
        [("hazel", Hazel), ("coffee fruit", CoffeeFruit), ("bare coffee", CoffeeBare), ("tree", TreeA), ("rock", Rock), ("copper", Copper)];

    private static readonly string[] CallNames = ["TargetOf", "Hit by the bot", "HitWith nobody", "HitWith nobody, no drops"];

    /// <summary>One public harvest call, logged before it is made: the last such line names the one that ended a server.</summary>
    private HarvestStatus Ask(EntityId e, int how, string what)
    {
        Say("CALL", $"{CallNames[how]} on {what} entity {e}");
        return how switch
        {
            0 => Harvesting.TargetOf(e).Status,
            1 => Harvesting.Hit(e, _bot).Status,
            2 => Harvesting.HitWith(e, new HarvestHit()).Status,
            _ => Harvesting.HitWith(e, new HarvestHit { Drops = HarvestDrops.None }).Status,
        };
    }

    private static string Tally(Dictionary<string, int> answers) =>
        string.Join(", ", answers.OrderByDescending(a => a.Value).Select(a => $"{a.Value} {a.Key}"));

    private static void Count(Dictionary<string, int> answers, string key) => answers[key] = answers.GetValueOrDefault(key) + 1;

    private async Task Fresh(int age, int count, string mode)
    {
        var kinds = mode == "bushes" ? NodeKinds[..3] : NodeKinds;
        var home = Pos(_bot);
        List<WorldPosition> spots = [];
        for (var i = 0; spots.Count < count && i < count * 4; i++)
        {
            try { spots.Add(await On(home, -14 + 2 * (i % 15), -14 + 2 * (i / 15), 0.05)); }
            catch (InvalidOperationException) { }  // rock up to the top
        }
        var born = _now;
        List<long> arrived = [];
        async Task<EntityId> One(int i)
        {
            var e = await Put(kinds[i % kinds.Length].Template, spots[i]);
            arrived.Add(_now);
            return e;
        }
        var ids = await Task.WhenAll(Enumerable.Range(0, spots.Count).Select(One).ToList());
        if (age > 0) await Steps(age);
        Say("INFO", $"{ids.Length} nodes; the spawns answered {arrived.Min() - born} to {arrived.Max() - born} step(s) after the call; " +
                    $"asked {_now - born} step(s) after it (age {age})");
        Dictionary<string, int> answers = [];
        for (var i = 0; i < ids.Length; i++)
            Count(answers, Ask(ids[i], i / kinds.Length % 4, kinds[i % kinds.Length].Name).ToString());
        Say("INFO", $"age {age}: {ids.Length} public calls answered: {Tally(answers)}");
        await Steps(60);
        answers = [];
        for (var i = 0; i < ids.Length; i++)
            if (World.Exists(ids[i])) Count(answers, Ask(ids[i], 0, kinds[i % kinds.Length].Name).ToString());
        Say("INFO", $"60 steps later, TargetOf on those still there: {Tally(answers)}");
        Check(true, $"age {age}: {ids.Length} public harvest calls on fresh nodes, and again 60 steps later; the server runs on");
        Clear();
    }

    private async Task Land(int places)
    {
        var home = Pos(_bot);
        (int X, int Z)[] away = [(600, 0), (0, 600), (-600, 0), (0, -600), (600, 600), (-600, -600), (1200, 0), (0, 1200)];
        int[] ages = [0, 1, 2, 5, 20];
        var asked = new HashSet<EntityId>(World.Find("DynamicMiningNode"));
        var waiting = new Dictionary<EntityId, (long First, int Next)>();
        var calls = 0;
        Dictionary<string, int> answers = [];
        for (var p = 0; p < places; p++)
        {
            if (PlayerStates.Is(_bot, PlayerStateId.Dead)) await Players.Revive(_bot, 1);
            Combat.Heal(_bot, 100000);
            var target = new WorldPosition(home.X + away[p % away.Length].X, home.Y + 40, home.Z + away[p % away.Length].Z);
            var fresh = 0;
            var move = Teleport.To(_bot, target, new TeleportOptions { FindGround = true, Checkpoint = true });
            await Drive((step, _) =>
            {
                Combat.Heal(_bot, 100000);
                foreach (var e in World.Find("DynamicMiningNode").Concat(World.Find("DefaultInventory")))
                {
                    if (asked.Add(e)) { waiting[e] = (_now, 0); fresh++; }
                }
                foreach (var (e, w) in waiting.ToList())
                {
                    if (_now - w.First < ages[w.Next]) continue;
                    if (!World.Exists(e)) { waiting.Remove(e); continue; }
                    // TargetOf in every age; the hits only at the oldest, so a node is there to be asked again
                    Count(answers, Ask(e, 0, $"place {p + 1}, age {ages[w.Next]},").ToString());
                    calls++;
                    if (w.Next + 1 < ages.Length) waiting[e] = (w.First, w.Next + 1);
                    else
                    {
                        waiting.Remove(e);
                        if (calls % 3 == 0) { Ask(e, 1 + calls / 3 % 3, $"place {p + 1}, age 20,"); calls++; }
                    }
                }
                return step >= 400;
            });
            var moved = await move;
            Say("INFO", $"place {p + 1}: {(moved.Ok ? $"the bot moved {F(Flat(moved.Position, home))} m from where it began" : moved.Reason)}; " +
                        $"{fresh} nodes appeared, {calls} public calls so far");
            var near = World.Find("DynamicMiningNode").Where(e => World.Transform(e) is { } t && Flat(t.Position, Pos(_bot)) < 250).ToList();
            foreach (var e in near) { Count(answers, Ask(e, 0, $"place {p + 1}, all at once,").ToString()); calls++; }
            Say("INFO", $"place {p + 1}: all {near.Count} nodes within 250 m asked about in one step");
        }
        Say("INFO", $"answers over {calls} public calls: {Tally(answers)}");
        Check(true, $"{calls} public harvest calls on nodes the world loaded at {places} places; the server runs on");
        await Teleport.To(_bot, home with { Y = home.Y + 0.5 }, new TeleportOptions { FindGround = true, Checkpoint = true });
    }

    private async Task Kills(int count, int rounds, string how)
    {
        for (var round = 1; round <= rounds; round++)
        {
            var home = Pos(_bot);
            List<EntityId> mine = [];
            for (var i = 0; mine.Count < count && i < count * 3; i++)
            {
                WorldPosition at;
                try { at = await On(home, 5 + 2 * (i % 6), -10 + 2 * (i / 6), 0.3); }
                catch (InvalidOperationException) { continue; }  // rock up to the top
                var e = await Put(Fighter, at);
                Creatures.Of(e).AiEnabled = false;
                mine.Add(e);
            }
            await Steps(100);
            var wild = Wild(Pos(_bot));
            var all = wild.Concat(mine.Where(e => World.Exists(e) && Combat.TryGetHealth(e, out var h) && h.Current > 0)).ToList();
            Say("INFO", $"round {round}: {all.Count} kills, {wild.Count} of them the world's, {how}");
            var clock = Stopwatch.StartNew();
            if (how == "once") await Task.WhenAll(all.Select(e => Combat.Kill(e)).ToList());
            else
                foreach (var e in all)
                {
                    await Combat.Kill(e);
                    if (how == "spread") await Steps(5);
                }
            var took = clock.Elapsed.TotalMilliseconds;
            await Steps(300);
            var down = all.Count(Felled);
            Check(down == all.Count, $"round {round}: {down} of {all.Count} down {how}, {F(took)} ms; the server runs on");
            Clear();
            if (PlayerStates.Is(_bot, PlayerStateId.Dead)) await Players.Revive(_bot, 1);
            Combat.Heal(_bot, 100000);
        }
    }

    private (int, uint, uint) Xp() => Progression.Get(_bot) is { } p ? (p.Level, p.Experience, p.ExperiencePending) : (-1, 0u, 0u);

    // extra (--only refell): a tree felled plainly and one felled by the blow after a canceled one, by turns
    private async Task Refell()
    {
        var home = Pos(_bot);
        var creature = await Put(Fighter, await Beside(home, 3));
        await Steps(50);
        Creatures.Of(creature).AiEnabled = false;
        List<int> plain = [], after = [];
        for (var i = 0; i < 24; i++)
        {
            var cancel = i % 2 == 1;
            WorldPosition at;
            try { at = await On(home, 8 + 14 * (i % 4), -35 + 14 * (i / 4)); }
            catch (InvalidOperationException e) { Say("INFO", e.Message); continue; }
            var node = await Put(TreeA, at);
            await Steps(50);
            if (!await Until(() => Harvesting.TargetOf(node).Ok, 100)) { Say("INFO", $"tree {i}: no harvest target"); continue; }
            var before = Near(at);
            if (cancel)
            {
                using (Events.On<EntityHurtEvent>(e => { if (e.Target == node) e.Cancel(); }))
                {
                    Harvesting.HitWith(node, new HarvestHit { By = creature });
                    await Steps(100);
                }
                if (Felled(node)) { Say("INFO", $"tree {i} fell despite the cancel"); continue; }
            }
            Harvesting.HitWith(node, new HarvestHit { By = creature });
            await Steps(150);
            if (!Felled(node)) { Say("INFO", $"tree {i} stands"); continue; }
            (cancel ? after : plain).Add(Made(at, before, node).Drops);
        }
        Say("INFO", $"drops of trees felled plainly: [{string.Join(" ", plain)}]");
        Say("INFO", $"drops of trees felled by the blow after a canceled one: [{string.Join(" ", after)}]");
        if (plain.Count < 8 || after.Count < 8) Say("ERROR", $"too few trees: {plain.Count} plain, {after.Count} after a canceled blow");
        else Check(after.Count(n => n == 0) <= plain.Count(n => n == 0) + 1 && after.Average() >= plain.Average() * 0.7,
            $"a canceled blow costs the next one nothing: plain mean {plain.Average():0.##} ({plain.Count(n => n == 0)} of {plain.Count} dropped nothing), " +
            $"after a canceled blow mean {after.Average():0.##} ({after.Count(n => n == 0)} of {after.Count} dropped nothing)");
        Clear();
    }

    private async Task Trees()
    {
        if (!Capabilities.Is(Harvesting.Capability))
        {
            Say("SKIP", $"harvesting is off: {Capabilities.Why(Harvesting.Capability)}");
            return;
        }
        var home = Pos(_bot);
        var creature = await Put(Fighter, await Beside(home, 3));
        await Steps(50);
        Creatures.Of(creature).AiEnabled = false;
        // one tree nothing ever touches: it must stand at the end, or the lab's ground takes nodes away by itself
        var untouched = await Put(TreeA, await On(home, -6, 6));
        var row = 0;
        async Task<WorldPosition> Spot()
        {
            while (true)
            {
                var i = row++;
                try { return await On(home, 8 + 14 * (i % 4), -24 + 14 * (i / 4)); }
                catch (InvalidOperationException) when (row < 40) { }  // no ground that far out: the next place
            }
        }

        // a node that stands for two seconds before anything touches it: one that the game takes away by itself (not on
        // the ground) would look felled
        async Task<(EntityId Node, WorldPosition At)> Node(string template, WorldPosition? where = null)
        {
            WorldPosition at;
            EntityId node;
            for (var tries = 1; ; tries++)
            {
                at = where ?? await Spot();
                node = await Put(template, at);
                await Steps(50);
                if (await Until(() => Harvesting.TargetOf(node).Ok, 100) && World.Exists(node)) break;
                var why = $"{template} did not stay as a harvest target at {F(at.X)} {F(at.Y)} {F(at.Z)}: {Harvesting.TargetOf(node).Reason}";
                if (tries == 3 || where is not null) throw new InvalidOperationException(why);
                Say("INFO", why + "; the next place");
            }
            return (node, at);
        }

        var counted = false;  // the drop count has seen drops, on the plain tree the bot felled first
        async Task Fell(string label, string template, EntityId by, HarvestDrops drops)
        {
            var (node, at) = await Node(template);
            var before = Near(at);
            var health = HealthOf(node);
            var status = "not hit";
            if (!(Plant("stand") && drops == HarvestDrops.Normal && by != _bot))  // the bot's own proves the drop count
                status = Harvesting.HitWith(node, new HarvestHit { By = by, Drops = Plant("drops") ? HarvestDrops.Normal : drops }).Status.ToString();
            await Steps(100);
            var made = Made(at, before, node);
            var felled = Felled(node);
            var text = $"{label}: {status}, down {felled} (health {health} -> {HealthOf(node)}), {made.Drops} dropped item(s) [{made.Names}]";
            if (drops == HarvestDrops.None && !counted) Say("SKIP", $"the drop count is not proven here, so nothing was asked: {text}");
            else Check(felled && (drops == HarvestDrops.None ? made.Drops == 0 : made.Drops > 0), text);
            if (made.Drops > 0 && drops == HarvestDrops.Normal) counted = true;
        }

        await Fell("tree felled by the bot", TreeA, _bot, HarvestDrops.Normal);
        await Fell("tree felled by a creature", TreeA, creature, HarvestDrops.Normal);
        await Fell("tree felled by nobody", TreeB, default, HarvestDrops.Normal);
        await Fell("rock broken by a creature", Rock, creature, HarvestDrops.Normal);
        await Fell("copper node broken by nobody", Copper, default, HarvestDrops.Normal);
        await Fell("tree felled by a creature without drops", TreeB, creature, HarvestDrops.None);
        await Fell("tree felled by nobody without drops", TreeA, default, HarvestDrops.None);
        await Fell("tree felled by the bot without drops", TreeB, _bot, HarvestDrops.None);
        await Fell("rock broken by a creature without drops", Rock, creature, HarvestDrops.None);

        // the bot's experience for a creature's blow next to it
        {
            var (node, _) = await Node(TreeA, await On(home, 4, 5));
            var before = Xp();
            Harvesting.HitWith(node, new HarvestHit { By = creature });
            if (Plant("xp")) await Progression.AddExperience(_bot, 25);
            await Steps(100);
            var after = Xp();
            Check(before.Item1 >= 0 && before == after && Felled(node),
                $"the bot's experience for a creature's blow 6 m away: (level, points, pending) {before} before, {after} after");
            var own = await Node(TreeB);
            Harvesting.HitWith(own.Node, new HarvestHit { By = _bot });
            await Steps(100);
            Say("INFO", $"for its own felling: {Xp()} (quests and statistics: no API reads them)");
        }

        // a canceled blow, then a normal one
        {
            var (node, at) = await Node(TreeA);
            var before = Near(at);
            var wide = Near(at, 20);
            var health = HealthOf(node);
            var seen = 0;
            using (Events.On<EntityHurtEvent>(e =>
                   {
                       if (e.Target != node) return;
                       seen++;
                       if (!Plant("nocancel")) e.Cancel();
                   }))
            {
                Harvesting.HitWith(node, new HarvestHit { By = creature });
                await Steps(100);
            }
            var kept = Made(at, before, node);
            var stands = !Felled(node) && kept.Drops == 0;
            Check(seen > 0 && stands, $"a canceled blow: {seen} hurt event(s), the tree stands with nothing on the ground: {stands} " +
                                      $"(health {health} -> {HealthOf(node)}, {kept.Drops} dropped item(s) [{kept.Names}], DynamicMiningNode {Component(node, "DynamicMiningNode")})");
            Harvesting.HitWith(node, new HarvestHit { By = creature });
            await Steps(100);
            var made = Made(at, before, node);
            var far = Made(at, wide, node, 20);
            Check(Felled(node), $"the next blow on that tree: down {Felled(node)} (health {HealthOf(node)}), {made.Drops} dropped item(s) within 6 m, {far.Drops} within 20 m [{far.Names}]");
        }

        // what the review says is not harvested
        // A bush that is also gathered by hand: Ok means the blow fells it and pays, NotHarvestable that nothing happens.
        async Task Honest(string label, string template, EntityId by)
        {
            var at = await Spot();
            var node = await Put(template, at);
            await Steps(75);
            var before = Near(at);
            // planted: the answer is taken and no blow is sent, so the two disagree
            var r = Plant("ripe") ? Harvesting.TargetOf(node) : Harvesting.HitWith(node, new HarvestHit { By = by });
            await Steps(100);
            var made = Made(at, before, node);
            var felled = Felled(node);
            var honest = r.Ok ? felled && made.Drops > 0 : r.Status == HarvestStatus.NotHarvestable && !felled && made.Drops == 0;
            Check(honest, $"{label}: {r.Status}, fell {felled}, {made.Drops} dropped item(s) [{made.Names}]: the answer and the blow {(honest ? "agree" : "disagree")}");
        }

        async Task Refused(string label, string template, EntityId by, HarvestDrops drops)
        {
            var at = await Spot();
            var node = await Put(template, at);
            await Steps(75);
            if (!World.Exists(node)) throw new InvalidOperationException($"{label}: it did not stay in the world");
            var before = Near(at);
            var health = HealthOf(node);
            var r = Harvesting.HitWith(node, new HarvestHit { By = by, Drops = drops });
            if (Plant("ripe")) Spawn.Destroy(node);  // planted: the node is gone though it was refused
            await Steps(50);
            var made = Made(at, before, node);
            Check(r.Status == HarvestStatus.NotHarvestable && !Felled(node),
                $"{label}: {r.Status}, still standing {!Felled(node)} (health {health} -> {HealthOf(node)}), {made.Drops} dropped item(s): {r.Reason}");
        }

        await Honest("ripe hazelnut bush", Hazel, creature);
        await Honest("coffee tree with fruit", CoffeeFruit, creature);
        await Refused("coffee tree without fruit", CoffeeBare, creature, HarvestDrops.Normal);
        await Refused("skill point plant, by a creature", SkillPlant, creature, HarvestDrops.Normal);
        await Refused("skill point plant, by nobody", SkillPlant, default, HarvestDrops.Normal);
        await Refused("node with an inventory of its own, without drops", Container, creature, HarvestDrops.None);

        var standing = World.Exists(untouched) && !Felled(untouched);
        Say(standing ? "INFO" : "ERROR", $"the tree nothing touched: {(standing ? "stands" : "gone or felled, so the ground takes nodes away and the lines above prove nothing")}");
        Clear();
        await Hundred(home);
        Clear();
    }

    private async Task Hundred(WorldPosition home)
    {
        var count = Plant("overflow") ? 300 : 100;
        var creature = await Put(Fighter, await Beside(home, 3));
        await Steps(50);
        Creatures.Of(creature).AiEnabled = false;
        List<EntityId> trees = [];
        for (var i = 0; i < count * 8 / 5; i++)
            trees.Add(await Put(TreeA, await On(home, 7 + 3 * (i % 16), -24 + 3 * (i / 16))));
        await Steps(300);
        trees = trees.Where(t => World.Exists(t) && Harvesting.TargetOf(t).Ok).Take(count).ToList();
        var ready = trees.Count(t => World.Exists(t) && Harvesting.TargetOf(t).Ok);
        var usual = _wall.TakeLast(50).Order().ElementAt(25);
        var hit = 0;
        var clock = Stopwatch.StartNew();
        foreach (var tree in trees.Skip(Plant("few") ? 1 : 0))
            if (Harvesting.HitWith(tree, new HarvestHit { By = creature }).Ok)
                hit++;
        clock.Stop();
        _wall.Clear();
        await Steps(15);
        var worst = _wall.Max();
        await Steps(150);
        var down = trees.Count(Felled);
        Check(down == count && ready == count,
            $"{count} trees in one step: {ready} ready, {hit} hit, {down} down; the calls took {F(clock.Elapsed.TotalMilliseconds)} ms, " +
            $"a step before {F(usual)} ms (median), the longest of the 15 after {F(worst)} ms");
    }

    // ---- 2: flight ----

    private async Task Flight()
    {
        if (!Capabilities.Is("creature_control.flight"))
        {
            Say("SKIP", $"creature flight is off: {Capabilities.Why("creature_control.flight")}");
            return;
        }
        var home = Pos(_bot);
        var flyer = await Put(Flyer, home with { X = home.X - 5, Y = home.Y + 65 });
        if (!await Until(() => World.Has(flyer, "DynamicFlying"), 250))
        {
            Say("ERROR", "the flyer got no flight body");
            return;
        }
        await Steps(100);
        var request = CreatureControl.Acquire(EntityRef.Of(flyer), ControlRole.PetFollow, CreatureControl.NewRequestId());
        if (!request.Ok)
        {
            Say("ERROR", $"no control lease: {request.Reason}");
            return;
        }
        var lease = request.Lease;
        var active = await CreatureControl.WaitActive(lease, 5);
        var grant = CreatureControl.Inspect(lease);
        if (!active.Ok || grant is null)
        {
            Say("ERROR", $"the lease never became active: {active.Reason}");
            return;
        }
        var started = CreatureControl.StartFlight(grant, new FlightProfile(6, 4, 20, 14));
        if (!await Until(() => CreatureControl.InspectFlight(grant).Phase == FlightPhase.Airborne, 300))
        {
            Say("ERROR", $"no take-off: {started.Result}, {CreatureControl.InspectFlight(grant).Phase}");
            return;
        }
        var refused = 0;
        void Order(WorldPosition place, float? max)
        {
            var r = CreatureControl.DriveFlightVelocity(grant, new FlightVelocity(Vector3.Zero, Vector3.UnitX) { Place = place, MaxMetresPerSecond = max });
            if (r != FlightResult.Accepted && refused++ == 0) Say("INFO", $"an order was refused: {r}");
        }

        // held at a place
        {
            var here = Pos(flyer);
            var place = here with { X = here.X + 8, Y = here.Y + 2 };
            double t = 0, worstAxis = 0, sum = 0;
            var n = 0;
            await Drive((_, dt) =>
            {
                var p = Pos(flyer);
                if (t > 6)
                {
                    worstAxis = Math.Max(worstAxis, Math.Max(Math.Abs(p.X - place.X), Math.Max(Math.Abs(p.Y - place.Y), Math.Abs(p.Z - place.Z))));
                    sum += Dist(p, place);
                    n++;
                }
                Order(Plant("place") ? place with { X = place.X + 0.5 } : place, 4);
                t += dt;
                return t >= 26;
            });
            var at = Pos(flyer);
            Check(refused == 0 && n > 100 && worstAxis <= 0.0006,
                $"held at a place 8.2 m off, max 4 m/s: over {n} steps (20 s, from 6 s on, {F(20.0 / Math.Max(1, n) * 1000)} ms a step) worst on one axis {Mm(worstAxis)}, " +
                $"mean distance {Mm(sum / Math.Max(1, n))}, last off by x {Mm(at.X - place.X)} y {Mm(at.Y - place.Y)} z {Mm(at.Z - place.Z)}, {refused} orders refused");
        }

        // one order, then none
        {
            var place = Pos(flyer) with { X = Pos(flyer).X + 1 };
            double t = 0, soon = 0;
            await Drive((i, dt) =>
            {
                if (i == 0 && !Plant("one")) Order(place, null);
                if (i == 3) soon = Dist(Pos(flyer), place);
                t += dt;
                return t >= 3;
            });
            Check(Dist(Pos(flyer), place) <= 0.005, $"one order 1 m away (no maximum), then none: {Mm(soon)} from the place 3 steps later, {Mm(Dist(Pos(flyer), place))} 3 s later");
        }

        // a place that moves, and PositionAhead
        var velocity = new Vector3(3, 0, 1.5f);
        {
            var start = Pos(flyer);
            double t = 0;
            List<double> lag = [], ahead = [];
            WorldPosition? said = null, saidBefore = null;
            var none = 0;
            WorldPosition Along(double seconds) => new(start.X + velocity.X * seconds, start.Y, start.Z + velocity.Z * seconds);
            await Drive((_, dt) =>
            {
                var p = Pos(flyer);
                var against = Plant("ahead") ? saidBefore : said;
                if (against is { } a) ahead.Add(Dist(p, a));
                if (t > 3) lag.Add(Dist(p, Along(t)));
                saidBefore = said;
                said = CreatureControl.ReadFlight(grant).PositionAhead;
                if (said is null) none++;
                Order(Along(Plant("moving") ? t : t + 2 * dt), 8);
                t += dt;
                return t >= 10;
            });
            var (highest, far) = (double.MinValue, Pos(flyer));
            for (var k = 0; k <= 8; k++)
                highest = Math.Max(highest, await Floor(start.X + (far.X - start.X) * k / 8, start.Z + (far.Z - start.Z) * k / 8, start.Y - 40));
            Say("INFO", $"the moving place: it came {F(Flat(start, far))} of {F(velocity.Length() * 10)} m; the flyer at y {F(start.Y)} to {F(far.Y)}, " +
                        $"the ground under its way up to y {F(highest)}");
            var turn = 0.0;
            said = saidBefore = null;
            var straight = ahead.Count;
            await Drive((i, _) =>
            {
                var p = Pos(flyer);
                var against = Plant("ahead") ? saidBefore : said;
                if (against is { } a) ahead.Add(Dist(p, a));
                saidBefore = said;
                said = CreatureControl.ReadFlight(grant).PositionAhead;
                if (said is null) none++;
                turn += 0.05;
                var v = new Vector3((float)Math.Cos(turn), 0, (float)Math.Sin(turn));
                CreatureControl.DriveFlightVelocity(grant, new FlightVelocity(5 * v, v));
                return i >= 120;
            });
            lag.Sort();
            var median = lag[lag.Count / 2];
            // two steps ahead with this step's length: off by the difference when the next one is longer or shorter, and a
            // rented server's steps differ by up to four sixtieths of a second (224 mm here). A planted wrong aim is 335 mm
            // off at the median
            Check(refused == 0 && median <= 0.06 && lag[^1] <= 0.3,
                $"a place moving at {F(velocity.Length())} m/s, aimed two steps ahead: distance from it over {lag.Count} steps median {Mm(median)}, worst {Mm(lag[^1])}");
            ahead.Sort();
            Check(ahead.Count > 200 && none <= 3 && ahead[^1] <= 0.002,
                $"PositionAhead against where the body is a step later: {ahead.Count} steps ({straight} straight, the rest turning at 5 m/s), median {Mm(ahead[ahead.Count / 2])}, worst {Mm(ahead[^1])}, {none} times none");
        }

        // released in the middle of a flight
        {
            var start = Pos(flyer);
            double t = 0;
            var before = start;
            double lastSecond = 0, seconds = 0;
            await Drive((_, dt) =>
            {
                var now = Pos(flyer);
                if (t > 3) (lastSecond, seconds) = (lastSecond + Flat(before, now), seconds + dt);
                before = now;
                Order(new WorldPosition(start.X - velocity.X * (t + 2 * dt), start.Y, start.Z - velocity.Z * (t + 2 * dt)), 8);
                t += dt;
                return t >= 4;
            });
            var was = lastSecond / Math.Max(0.001, seconds);
            if (was < 2.5) Say("ERROR", $"the creature was not on its way before the release ({F(was)} m/s): the two lines below prove nothing");
            else Say("INFO", $"before the release it flew at {F(was)} m/s");
            Creatures.Of(flyer).AiEnabled = false;
            var last = Pos(flyer);
            double usual = 0;
            var drift = Plant("drift");
            if (!drift) _ = CreatureControl.Release(lease);
            List<(double Step, double Flat, double Dt, double Y)> moves = [];
            var again = start;
            await Drive((i, dt) =>
            {
                var p = Pos(flyer);
                if (i > 0) moves.Add((Dist(last, p), Flat(last, p), dt, p.Y - last.Y));
                last = p;
                if (drift) Order(new WorldPosition(p.X - velocity.X * 2 * dt, p.Y, p.Z - velocity.Z * 2 * dt), 8);
                if (i == 1 && Plant("jump")) _ = Teleport.To(flyer, p with { X = p.X + 3 }, new TeleportOptions { FindGround = false });
                return i >= 100;
            });
            usual = velocity.Length() * moves.Average(m => m.Dt);
            var biggest = moves.Take(25).Max(m => m.Flat);
            var tail = moves.TakeLast(25).ToList();
            var speed = tail.Sum(m => m.Flat) / tail.Sum(m => m.Dt);
            Check(biggest <= 2 * usual,
                $"released at {F(velocity.Length())} m/s: the longest sideways step of the next second {F(biggest)} m (a step at that speed {F(usual)} m)");
            Check(speed <= 0.5, $"released: sideways speed 3 to 4 s later {F(speed)} m/s (height change over 4 s {F(moves.Sum(m => m.Y))} m)");
            if (drift) _ = CreatureControl.Release(lease);
        }
        Clear();
    }

    // ---- 3: blows ----

    private async Task Arm()
    {
        var home = Pos(_bot);
        var sword = await Items.Give(_bot, "Weapon_T1_1H_Sword_01");
        var shield = Items.Lookup("Shield_T1_DPS") is { } item ? (await Items.GiveEquip(_bot, item.Id, 1, EquipmentSlot.Shield)).ToString() : "no such item";
        Say("INFO", $"sword: {sword.Status}; shield: {shield}");
        _attacker = await Put(Fighter, await Beside(home, 2), 270);
        await Steps(50);
        Creatures.Of(_attacker).AiEnabled = false;
        await Steps(50);
        var at = Pos(_attacker);
        Say("INFO", $"attacker {F(at.X)} {F(at.Y)} {F(at.Z)}");
    }

    private record struct Outcome(HitResult Result, int Before, int After, int Hurt)
    {
        public readonly bool Landed => After < Before && !Result.Blocked;
        public readonly bool Stopped => After == Before && Result.Blocked;
        public override readonly string ToString() => $"{Result.State}{(Result.Blocked ? " blocked" : "")}, health {Before} -> {After}, {Hurt} hurt event(s), flags {Result.Flags}";
    }

    private async Task<Outcome> Blow(EntityId target, EntityId attacker, DamageOptions? options)
    {
        Combat.Heal(target, 100000);
        await Steps(15);
        var before = Combat.GetHealth(target)!.Value.Current;
        var hurt = 0;
        HitResult r;
        using (Events.On<EntityHurtEvent>(e => { if (e.Target == target) hurt++; }))
        {
            r = await Combat.DamageOfKind(target, 20, DamageType.Cut, attacker, options);
            await Steps(3);
        }
        return new Outcome(r, before, Combat.GetHealth(target)!.Value.Current, hurt);
    }

    private async Task<bool> Guard(bool up)
    {
        if (Plant("flip")) up = !up;
        _guardState = default;
        _press = up ? Bit("PlayerInputType", "Block") : 0;
        await Until(() => PlayerStates.Is(_bot, PlayerStateId.Blocking) == up, 75);
        await Steps(10);
        return PlayerStates.Is(_bot, PlayerStateId.Blocking);
    }

    private async Task Blows()
    {
        var front = Pos(_attacker);
        var me = Pos(_bot);
        var behind = new WorldPosition(2 * me.X - front.X, me.Y, 2 * me.Z - front.Z);
        var bit = false;
        var up = await Guard(true);
        if (!up && !Plant("flip"))
        {
            Say("INFO", "the held block key raised no guard; writing the Blocking state bit instead");
            bit = true;
            _press = 0;  // the key let go: the game could still answer it between two blows
            _guardState = _bot;
            await Steps(10);
            up = PlayerStates.Is(_bot, PlayerStateId.Blocking);
        }
        Say("INFO", $"the bot's guard is up: {up}{(bit ? " (state bit written by the lab)" : " (by the game, from the block key)")}");
        async Task Raise(bool wanted)
        {
            if (!bit) { await Guard(wanted); return; }
            if (Plant("flip")) wanted = !wanted;
            _guardState = wanted ? _bot : default;
            _unguard = wanted ? default : _bot;
            await Steps(30);
            _unguard = default;
        }
        var flip = Plant("flip");

        await Raise(false);
        var o = await Blow(_bot, _attacker, null);
        Check(o.Result.State == HitState.Applied && o.Landed, $"no guard, Blockable unset: {o}");
        o = await Blow(_bot, _attacker, new DamageOptions { Blockable = true });
        Check(o.Result.State == HitState.Applied && o.Landed, $"no guard, Blockable true: {o}");
        await Raise(true);
        o = await Blow(_bot, _attacker, new DamageOptions { Blockable = true });
        Check(o.Result.State == HitState.Applied && o.Stopped, $"guard up, Blockable true: {o}");
        o = await Blow(_bot, _attacker, null);
        Check(o.Result.State == HitState.Dropped && o.Stopped, $"guard up, Blockable unset: {o}");
        o = await Blow(_bot, _attacker, new DamageOptions { Blockable = flip || Plant("front") });
        Check(o.Result.State == HitState.Applied && o.Landed, $"guard up, Blockable false: {o}");
        o = await Blow(_bot, _attacker, new DamageOptions { Blockable = true, BlockFrom = flip || Plant("front") ? front : behind });
        Check(o.Result.State == HitState.Applied && o.Landed, $"guard up, Blockable true from behind: {o}");

        // two in one step, from the front and from behind: each its own answer
        Combat.Heal(_bot, 100000);
        await Raise(true);
        var a = Combat.DamageOfKind(_bot, 20, DamageType.Cut, _attacker, new DamageOptions { Blockable = true, BlockFrom = front });
        var b = Combat.DamageOfKind(_bot, 20, DamageType.Cut, _attacker, new DamageOptions { Blockable = true, BlockFrom = behind });
        var (ra, rb) = (await a, await b);
        Check(ra.Blocked && !rb.Blocked, $"two hits in one step, front then behind: front {ra.State} blocked {ra.Blocked} {ra.HealthBefore}->{ra.HealthAfter}; behind {rb.State} blocked {rb.Blocked} {rb.HealthBefore}->{rb.HealthAfter}");
        _press = 0;
        _guardState = default;
        await Steps(25);

        // a creature as the target; it faces the attacker
        var home = Pos(_bot);
        var target = await Put(Fighter, await On(front, 2, 0, 0.3), 270);
        await Steps(50);
        Creatures.Of(target).AiEnabled = false;
        await Steps(50);
        foreach (var (label, options) in new (string, DamageOptions?)[] { ("unset", null), ("true", new DamageOptions { Blockable = true }), ("false", new DamageOptions { Blockable = false }) })
        {
            o = await Blow(target, _attacker, options);
            Check(o.Result.State == HitState.Applied && (flip ? o.Stopped : o.Landed), $"creature without a guard, Blockable {label}: {o}");
        }
        _guardState = target;
        await Steps(10);
        o = await Blow(target, _attacker, new DamageOptions { Blockable = true });
        var held = TryRead<ulong>(target, "Actor", Field<ulong>("Actor", "currentState"), out var state) && (state & Bit("keen::actor::StateFlag", "Blocking")) != 0;
        if (held) Check(o.Stopped && !flip, $"creature with the Blocking state bit written by the lab, Blockable true: {o}");
        else Say("SKIP", $"a creature's guard: the written state bit does not stay, so nothing was asked ({o})");
        _guardState = default;
        Clear();
        _attacker = default;
    }

    private sealed record Offer(ulong Step, bool Repeat, int Amount);

    /// <summary>What one phase saw: per blow (impact) the landings, the damage they did, and the handler's calls.</summary>
    private sealed class Seen
    {
        public readonly Dictionary<uint, int> Landed = [];
        public readonly Dictionary<uint, List<int>> Damage = [];
        // each landing with what decides its damage: who struck (the lab's two are alike), which attack, how it hit
        public readonly List<(string Kind, int Amount)> Hits = [];
        public readonly Dictionary<uint, List<Offer>> Offers = [];
        public int Knocks;
        public ulong[] Kiln = [0, 0, 0, 0, 0];  // kiln.combat meanwhile: saw, held, let go, canceled, repeats
        public int Blows => Landed.Count;
        public int Most => Landed.Count == 0 ? 0 : Landed.Values.Max();
        public List<int> Amounts => Damage.Values.SelectMany(a => a).ToList();
    }

    /// <summary>The creatures attack the bot for that long; it is healed all the while.</summary>
    private Task Fought(List<EntityId> foes, int seconds)
    {
        double t = 0;
        return Drive((i, dt) =>
        {
            if (i % 12 == 0) Combat.Heal(_bot, 100000);
            // the attackers back at striking distance: a blow pushes the bot, and one can stay stuck on the terrain
            if (i % 100 == 0)
                for (var n = 0; n < foes.Count; n++)
                    if (World.Exists(foes[n]) && Flat(Pos(foes[n]), Pos(_bot)) > 3.5)
                        _ = Teleport.To(foes[n], Pos(_bot) with { X = Pos(_bot).X + (n == 0 ? 2.2 : -2.2) }, new TeleportOptions { FindGround = true });
            if (i % 100 == 0)
                foreach (var foe in foes)
                    if (World.Exists(foe)) Creatures.Of(foe).Command.Attack(_bot);
            t += dt;
            return t >= seconds;
        });
    }

    // Every blow with what could decide its damage, without and with a do-nothing handler in turn, in one start:
    // the same striker's same program is the only thing compared. A change over time then shows as time.
    private async Task Damage()
    {
        var home = Pos(_bot);
        var foes = new List<EntityId>();
        foreach (var away in new[] { 2.5, 3.5 }) foes.Add(await Put(Fighter, await Beside(home, away), 270));
        var who = new Dictionary<uint, string>();
        var blows = new List<(int Phase, uint Attacker, uint Program, string How, int Amount)>();
        var shown = new List<(int Phase, uint Attacker, uint Program, string How, int Amount, ulong Step, uint Impact)>();
        var phase = -1;
        static string Name(EntityId e) => World.Exists(e) && Creatures.Of(e).Inspect() is { } c ? $"{c.TemplateName} level {c.Level}, damage x{F(c.DamageMultiplier)}" : "not a creature";
        bool Ours(EntityId target, EntityId attacker) => target == _bot && attacker != _bot && !attacker.IsNone;
        using var landed = Events.On<EntityDamagedEvent>(e =>
        {
            if (phase < 0 || !Ours(e.Target, e.Attacker)) return;
            if (!who.ContainsKey(e.Attacker.Value)) who[e.Attacker.Value] = Name(e.Attacker);
            blows.Add((phase, e.Attacker.Value, e.ProgramId, $"part {(e.Target == e.RootTarget ? "body" : e.RootTarget.Value.ToString())}, {e.Attacks}, flags {e.Flags}", e.Amount));
        });
        var names = new[] { "without 1", "with 1", "without 2", "with 2" };
        for (var k = 0; k < 4; k++)
        {
            await Clearing(Pos(_bot));
            await Steps(10);
            using var sub = k % 2 == 1
                ? Events.On<EntityHurtEvent>(e =>
                {
                    if (phase >= 0 && Ours(e.Target, e.Attacker))
                        shown.Add((phase, e.Attacker.Value, e.ProgramId, $"part {(e.Part.IsNone ? "body" : e.Part.Value.ToString())}, flags {e.Flags}", e.Amount, e.Step, e.ImpactId));
                })
                : null;
            await Steps(5);
            var was = Combat.Status;
            phase = k;
            await Fought(foes, 20);
            await Steps(3);
            phase = -1;
            var now = Combat.Status;
            var here = blows.Where(b => b.Phase == k).ToList();
            Say("INFO", $"{names[k]}: {here.Count} blow(s) landed, {shown.Count(o => o.Phase == k)} shown to the handler; kiln.combat held " +
                        $"{(now?.HitsHeld ?? 0) - (was?.HitsHeld ?? 0)}, let {(now?.HitsReleased ?? 0) - (was?.HitsReleased ?? 0)} go, {(now?.RepeatHits ?? 0) - (was?.RepeatHits ?? 0)} repeat(s)");
            foreach (var g in here.GroupBy(b => (b.Attacker, b.Program, b.How)).OrderBy(g => g.Key.Attacker).ThenBy(g => g.Key.Program))
                Say("INFO", $"{names[k]}:   attacker {g.Key.Attacker} ({who[g.Key.Attacker]}){(foes.Any(f => f.Value == g.Key.Attacker) ? " [the lab's]" : "")}, program {g.Key.Program}, {g.Key.How}: {string.Join(" ", g.Select(b => b.Amount))}");
        }
        var bare = blows.Where(b => b.Phase % 2 == 0).ToLookup(b => (b.Attacker, b.Program), b => b.Amount);
        var held = blows.Where(b => b.Phase % 2 == 1).ToLookup(b => (b.Attacker, b.Program), b => b.Amount);
        var both = held.Select(g => g.Key).Where(bare.Contains).ToList();
        var compared = both.Sum(k => held[k].Count());
        var differ = both.SelectMany(k => held[k].Where(a => !bare[k].Contains(a)).Select(a => $"attacker {k.Attacker} program {k.Program} did {a}, without {string.Join(" ", bare[k].Distinct().Order())}")).ToList();
        var text = $"the same creature's same attack does the same under a handler: {both.Count} striker-and-program pair(s) seen both ways, {compared} blows under the handler compared, " +
                   $"{differ.Count} with another amount{(differ.Count > 0 ? $" ({string.Join("; ", differ.Distinct())})" : "")}";
        if (compared < 3) Say("SKIP", "damage, same striker and program: fewer than 3 comparable blows, nothing was asked: " + text);
        else Check(differ.Count == 0, text);
        // records of one blow: the handler's events per impact, and the steps they were held in
        var multi = shown.GroupBy(o => (o.Phase, o.Impact, o.Attacker)).Where(g => g.Count() > 1).ToList();
        Say("INFO", $"under the handler {shown.Count} event(s) for {shown.Select(o => (o.Phase, o.Impact)).Distinct().Count()} blow(s); {multi.Count} blow(s) shown more than once" +
                    (multi.Count > 0 ? ": " + string.Join("; ", multi.Take(4).Select(g => string.Join(" then ", g.Select(o => $"{o.How} {o.Amount} at step {o.Step}")))) : ""));
        Clear();
    }

    private async Task Attacks()
    {
        const int chosen = 7;
        var foes = new List<EntityId>();
        var seen = new Seen();
        var how = "watch";
        bool Ours(EntityId target, EntityId attacker) => target == _bot && attacker != _bot && !attacker.IsNone;
        // any creature's blow counts, a wild one's as much as the two the lab put there
        using var landed = Events.On<EntityDamagedEvent>(e =>
        {
            if (!Ours(e.Target, e.Attacker)) return;
            seen.Landed[e.ImpactId] = seen.Landed.GetValueOrDefault(e.ImpactId) + (Plant("double") && how == "through" ? 2 : 1);
            if (!seen.Damage.TryGetValue(e.ImpactId, out var list)) seen.Damage[e.ImpactId] = list = [];
            list.Add(e.Amount);
            seen.Hits.Add(($"{(foes.Contains(e.Attacker) ? "lab" : $"wild {e.Attacker.Value}")}/{e.AttackCategory}/{e.Flags}", e.Amount));
        });

        // what kiln.combat saw and did meanwhile: whether the attackers swung at all, and where a hit went
        static ulong[] Counts() => Combat.Status is { } s ? [s.HitsSeen, s.HitsHeld, s.HitsReleased, s.HitsCanceled, s.RepeatHits] : [0, 0, 0, 0, 0];
        async Task<Seen> Phase(string name, int seconds)
        {
            // two fresh attackers for each phase: after a phase or two the same ones can stand by and not swing
            foreach (var foe in foes)
                if (World.Exists(foe)) Spawn.Destroy(foe);
            foes.Clear();
            await Back(0);
            foreach (var away in new[] { 2.5, 3.5 }) foes.Add(await Put(Fighter, await Beside(Pos(_bot), away), 270));
            await Steps(30);
            await Clearing(Pos(_bot));  // only the lab's two strike, as far as the world lets it
            await Steps(5);  // a blow already on its way lands before the count starts
            how = name;
            var now = seen = new Seen();
            var was = Counts();
            await Fought(foes, seconds);
            await Steps(3);  // the last blow held is put back
            now.Kiln = Counts().Zip(was, (after, before) => after - before).ToArray();
            Say("INFO", $"{name}: kiln.combat saw {now.Kiln[0]}; {now.Blows} blow(s) landed, damage [{string.Join(" ", now.Amounts.Order())}], {now.Offers.Count} offered; " +
                        $"kiln.combat held {now.Kiln[1]}, let {now.Kiln[2]} go, canceled {now.Kiln[3]}, {now.Kiln[4]} repeat(s); " +
                        $"the bot {(PlayerStates.Is(_bot, PlayerStateId.Dead) ? "is dead" : "lives")}; " +
                        string.Join(", ", now.Hits.GroupBy(h => h.Kind).OrderBy(g => g.Key).Select(g => $"[{g.Key}: {string.Join(" ", g.Select(h => h.Amount).Order())}]")));
            seen = new Seen();  // what comes between two phases belongs to neither
            return now;
        }

        // no handler at all: what the game does by itself
        var watch = await Phase("watch", 30);

        void Handler(EntityHurtEvent e)
        {
            if (!Ours(e.Target, e.Attacker)) return;
            if (!seen.Offers.TryGetValue(e.ImpactId, out var list)) seen.Offers[e.ImpactId] = list = [];
            list.Add(new Offer(e.Step, Plant("repeat") ? !e.IsRepeat : e.IsRepeat, e.Amount));
            if (how == "cancel" || (how == "through" && Plant("eat"))) e.Cancel();
            else if (how == "set") e.Amount = Plant("amount") ? chosen + 1 : chosen;
            else if (how == "zero") e.Amount = 0;
        }

        Seen through, cancel, changed, zero;
        using (Events.On<EntityHurtEvent>(Handler))
        {
            through = await Phase("through", 30);
            cancel = await Phase("cancel", 20);
            changed = await Phase("set", 20);
            zero = await Phase("zero", 20);
        }
        var again = await Phase("again", 30);
        Seen knock;
        using (Events.On<EntityKnockbackEvent>(e => { if (Ours(e.Target, e.Attacker)) seen.Knocks++; }))
            knock = await Phase("knock", 20);

        var bare = watch.Blows + again.Blows;
        var plain = watch.Hits.Concat(again.Hits).ToLookup(h => h.Kind, h => h.Amount);
        // against the same striker, attack and flags without a handler; a kind never seen without one says nothing
        (int Compared, int Other, List<string> Which) Against(Seen phase)
        {
            var same = phase.Hits.Where(h => plain.Contains(h.Kind)).ToList();
            var other = same.Where(h => !plain[h.Kind].Contains(h.Amount)).ToList();
            return (same.Count, other.Count, other.Select(h => $"{h.Kind} did {h.Amount}, without {string.Join(" ", plain[h.Kind].Distinct().Order())}").Distinct().ToList());
        }
        // How often the creatures swing differs widely from phase to phase (2 to 16 in 30 s with no handler at all), so
        // a count says nothing by itself: every hit kiln.combat held must come back (or be canceled), and every blow
        // the handler was shown must land.
        static (ulong Held, ulong Back) Held(Seen x) => (x.Kiln[1], x.Kiln[2] + x.Kiln[3]);
        var lost = through.Offers.Keys.Count(k => !through.Landed.ContainsKey(k));
        var text = $"a handler that does nothing keeps no blow from the player: kiln.combat held {Held(through).Held} hit(s) and gave {Held(through).Back} back, " +
                   $"{through.Offers.Count} blows shown to the handler, {through.Blows} landed, {lost} shown and not landed; without a handler {watch.Blows} and {again.Blows} blows in 2 x 30 s";
        if (Held(through).Held == 0) Say("SKIP", "blows under a handler: nothing was held, so nothing was asked: " + text);
        else Check(Held(through).Back >= Held(through).Held && through.Blows > 0 && lost <= 1, text);

        var offered = through.Offers.Count == 0 ? 0 : through.Offers.Values.Max(l => l.Count);
        var unseen = through.Landed.Keys.Count(k => !through.Offers.ContainsKey(k));
        var unlanded = through.Offers.Keys.Count(k => !through.Landed.ContainsKey(k));
        var repeats = through.Offers.Values.SelectMany(l => l).Count(o => o.Repeat);
        var most = new[] { watch, through, changed, again, knock }.Max(x => x.Most);
        text = $"one blow lands once and the handler is asked once: {through.Blows} blows with it, at most {offered} hurt event(s) per blow and " +
               $"{through.Most} landing(s) ({most} in any phase), {unseen} landed unasked, {unlanded} asked and not landed, {repeats} marked IsRepeat";
        if (through.Blows < 3) Say("SKIP", "one blow lands once: fewer than 3 blows came, nothing was asked: " + text);
        else Check(offered == 1 && most == 1 && repeats == 0 && unseen == 0 && unlanded <= 1, text);

        var (compared, other, which) = Against(through);
        var unequal = through.Landed.Keys.Count(k => through.Offers.TryGetValue(k, out var o) && through.Damage[k][0] != o[0].Amount);
        text = $"under the handler a blow does the damage it does without: {compared} of {through.Blows} blows have a like one without it (same striker, attack, flags), " +
               $"{other} of them with another amount{(which.Count > 0 ? $" ({string.Join("; ", which)})" : "")}, {unequal} landed with another amount than the handler was shown";
        if (compared < 3 || bare < 4) Say("SKIP", "damage under a handler: too few comparable blows, nothing was asked: " + text);
        else Check(other == 0 && unequal == 0, text);

        text = $"a canceled blow does no damage: {cancel.Offers.Count} blows offered, {cancel.Blows} landed";
        if (cancel.Offers.Count < 3) Say("SKIP", "cancel: fewer than 3 blows were offered, nothing was asked: " + text);
        else Check(cancel.Blows == 0, text);
        var wrong = 0;
        var again2 = 0;
        foreach (var list in cancel.Offers.Values)
            for (var i = 0; i < list.Count; i++)
            {
                var soon = i > 0 && list[i].Step - list[i - 1].Step <= 2;
                if (soon) again2++;
                if (list[i].Repeat != soon) wrong++;
            }
        text = $"a handler that cancels, 20 s: {cancel.Offers.Count} blows, {cancel.Offers.Values.Sum(l => l.Count)} offers, {again2} of them again within 2 steps, {wrong} with the wrong IsRepeat";
        if (cancel.Offers.Count < 3) Say("SKIP", "IsRepeat: fewer than 3 blows came, nothing was asked: " + text);
        else if (again2 == 0 && wrong == 0) Say("SKIP", "IsRepeat true: no canceled blow was offered again, only false was seen: " + text);
        else Check(wrong == 0, text);

        text = $"an amount the handler sets is the damage done: set to {chosen}, {changed.Offers.Count} blows offered, {changed.Blows} landed with [{string.Join(" ", changed.Amounts.Order())}]";
        if (changed.Offers.Count < 3) Say("SKIP", "a changed amount: fewer than 3 blows were offered, nothing was asked: " + text);
        else Check(changed.Blows >= changed.Offers.Count - 1 && changed.Amounts.All(a => a == chosen), text);

        offered = zero.Offers.Count == 0 ? 0 : zero.Offers.Values.Max(l => l.Count);
        var unmarked = zero.Offers.Values.Sum(l => (l.Count > 0 && l[0].Repeat ? 1 : 0) + l.Skip(1).Count(o => !o.Repeat));
        text = $"a handler that sets Amount = 0, 20 s: {zero.Offers.Count} blows, at most {offered} offer(s) per blow, {zero.Offers.Values.Count(l => l.Count > 1)} offered twice, {unmarked} with the wrong IsRepeat";
        if (zero.Offers.Count < 3) Say("SKIP", "Amount = 0: fewer than 3 blows came, nothing was asked: " + text);
        else Check(offered <= 2 && unmarked == 0, text);

        var strange = Against(knock).Other;
        text = $"a handler for knockbacks alone keeps no blow from the player: kiln.combat held {Held(knock).Held} hit(s) and gave {Held(knock).Back} back, {knock.Blows} blows landed, " +
               $"{knock.Knocks} knockback event(s), at most {knock.Most} landing(s) per blow, {strange} with another amount than without it";
        if (Held(knock).Held == 0) Say("SKIP", "blows under a knockback handler: nothing was held, so nothing was asked: " + text);
        else Check(Held(knock).Back >= Held(knock).Held && knock.Blows > 0 && knock.Most <= 1 && strange == 0, text);
        Clear();
    }

    // ---- 3b: a zone that asks again every tick ----

    // the entity templates that run Ball Lightning's program (c27c41b9)
    private static readonly string[] Orbs =
    [
        "14347212-efd8-4099-a2e1-7baa6d1be403", "9c0d69ee-3feb-4c55-b11f-8b639d009ccd",
        "07bf6e32-1966-4fe9-b4df-f038cc278242", "2366fc40-91ed-479a-8d21-7dfc27bc604e",
    ];

    private double _beside;

    private sealed record Cast(int Ticks, int MostLanded, int MostOffered, double Lost, string PerTick);

    /// <summary>One orb on the creature, cast by the bot's own hand as far as the game's program is concerned: what
    /// landed, grouped into the zone's ticks (500 ms apart; a second landing of one tick comes in the next step).</summary>
    private async Task<Cast> Orb(string template, EntityId foe, bool handler)
    {
        List<(ulong Step, int Lost)> landed = [];
        List<ulong> offered = [];
        Combat.Heal(foe, 100000);
        await Steps(25);
        using var damaged = Events.On<EntityDamagedEvent>(e =>
        {
            if (e.Target == foe) landed.Add((e.Step, e.HealthBefore - e.HealthAfter));
        });
        using var hurt = handler ? Events.On<EntityHurtEvent>(e => { if (e.Target == foe) offered.Add(e.Step); }) : null;
        var at = Pos(foe);
        var orb = await Abilities.RunImpact(Guid.Parse(template), at with { X = at.X - _beside, Y = at.Y + 1 }, new ImpactOptions { Root = _bot });
        double t = 0;
        await Drive((i, dt) =>
        {
            if (Combat.GetHealth(foe) is { } h && h.Current < h.Max / 2) Combat.Heal(foe, 100000);
            t += dt;
            return t >= 8;
        });
        if (World.Exists(orb)) Spawn.Destroy(orb);
        await Steps(50);

        List<List<(ulong Step, int Lost)>> ticks = [];
        foreach (var hit in landed)
            if (ticks.Count > 0 && hit.Step - ticks[^1][^1].Step <= 3) ticks[^1].Add(hit);
            else ticks.Add([hit]);
        var most = 0;
        for (var i = 0; i < offered.Count;)
        {
            var n = 1;
            while (i + n < offered.Count && offered[i + n] - offered[i + n - 1] <= 3) n++;
            most = Math.Max(most, n);
            i += n;
        }
        return new Cast(ticks.Count, ticks.Count == 0 ? 0 : ticks.Max(k => k.Count), most,
            ticks.Count == 0 ? 0 : ticks.Average(k => (double)k.Sum(h => h.Lost)),
            string.Join(" ", ticks.Take(16).Select(k => string.Join("+", k.Select(h => h.Lost)))));
    }

    private async Task Ball(int expected)
    {
        var home = Pos(_bot);
        var foe = await Spawn.Entity(Fighter, await Beside(home, 8), 270, new SpawnOptions { Tag = Tag, Flags = SpawnFlags.Transient, Level = 35 });
        _spawned.Add(foe);
        await Steps(75);
        Creatures.Of(foe).AiEnabled = false;
        await Steps(50);
        var template = "";
        Cast? plain = null;
        foreach (var beside in new[] { 0.0, 2.5 })
        {
            foreach (var candidate in Orbs)
            {
                _beside = beside;
                var cast = await Orb(candidate, foe, false);
                Say("INFO", $"template {candidate[..8]}, {F(beside)} m beside, no handler: {cast.Ticks} tick(s) landed on the creature");
                if (cast.Ticks < 3) continue;
                (template, plain) = (candidate, cast);
                break;
            }
            if (plain is not null) break;
        }
        if (plain is null)
        {
            Say("SKIP", "Ball Lightning: no orb the lab can start hit the creature, so nothing was asked");
            Clear();
            return;
        }
        var held = await Orb(template, foe, true);
        Say("INFO", $"health lost per tick without a handler: {plain.PerTick}");
        Say("INFO", $"health lost per tick with a handler that lets it through: {held.PerTick}");
        Check(plain.MostLanded == 1,
            $"Ball Lightning without a handler: {plain.Ticks} ticks, at most {plain.MostLanded} landing(s) per tick, mean {F(plain.Lost)} health per tick");
        Check(held.Ticks >= 3 && held.MostLanded == expected,
            $"Ball Lightning with a handler (expected to land {(expected == 1 ? "once" : "twice")} per tick): {held.Ticks} ticks, at most {held.MostLanded} landing(s) " +
            $"and {held.MostOffered} hurt event(s) per tick, mean {F(held.Lost)} health per tick ({F(held.Lost / Math.Max(0.001, plain.Lost))} times without a handler)");
        Clear();
    }

    // ---- 4: seats ----

    private float Size(EntityId e) => World.Transform(e)?.Scale.X ?? float.NaN;

    private async Task Scale()
    {
        if (Plant("keep")) await World.SetTransformScale(_bot, Scale3.Uniform(1.3f));
        await Steps(25);
        Say("INFO", $"size {F(Size(_bot))}");
        if (Plant("keep")) await World.SetTransformScale(_bot, Scale3.Uniform(1));
        // Only now, after the reading (ending a ride restores the size too): the unload gave the last mount its AI
        // back, and one of them killed the bot (12-24).
        Combat.Heal(_bot, 100000);
        await Clearing(Pos(_bot));
    }

    private async Task<(RideSnapshot Ride, EntityId Mount)> Board(float size, bool groundBlows)
    {
        var mount = await Put(MountName, await Beside(Pos(_bot), 3));
        await Steps(50);
        Creatures.Of(mount).AiEnabled = false;
        Combat.Heal(_bot, 100000);  // a "tamed" mount bites while its AI is still on
        await World.SetTransformScale(mount, Scale3.Uniform(size));
        await Steps(50);
        return (await BoardOn(mount, groundBlows), mount);
    }

    private async Task<RideSnapshot> BoardOn(EntityId mount, bool groundBlows)
    {
        var body = Attachments.Capture(EntityRef.Of(mount)) ?? throw new InvalidOperationException("the mount can't be captured");
        var ride = RideSeats.Board(new RideSeat(body, new AttachmentOffset(new Vector3(0, 2, 0), Quaternion.Identity), 10, true) { GroundBlows = groundBlows }, _bot);
        if (ride.Status != RideStatus.Refused)
            await Until(() => RideSeats.Inspect(ride.Id).Status == RideStatus.Active, 150);
        _ride = ride.Id;
        var now = ride.Status == RideStatus.Refused ? ride : RideSeats.Inspect(ride.Id);
        await Steps(50);
        return now;
    }

    private async Task Seat(float size, string way)
    {
        await Back(0);
        if (way == "own")
        {
            await World.SetTransformScale(_bot, Scale3.Uniform(0.8f));
            await Steps(25);
        }
        await Back(0);
        var own = Size(_bot);
        var (ride, mount) = await Board(size, false);
        if (ride.Status != RideStatus.Active)
        {
            Say("INFO", $"the ride did not start ({ride.Status}, {ride.Reason}; the mount is {(World.Exists(mount) ? "there" : "gone")}; " +
                        $"the bot {(PlayerStates.Is(_bot, PlayerStateId.Dead) ? "is dead" : "lives")}, health {HealthOf(_bot)}); once more");
            RideSeats.End(ride.Id);
            Clear();
            await Steps(100);
            await Back(0);  // no ride is asked of a dead rider
            (ride, mount) = await Board(size, false);
        }
        if (ride.Status != RideStatus.Active) SayHurts();
        var riding = Size(_bot);
        if (ride.Status != RideStatus.Active)
        {
            Say("ERROR", $"no ride: {ride.Status}, {ride.Reason}");
            return;
        }
        Check(Math.Abs(riding - size) < 0.02f, $"on a mount of size {F(size)} the rider (own size {F(own)}) has size {F(riding)}");
        if (way == "stay") return;
        if (way == "die") await Combat.Kill(mount);
        else RideSeats.End(ride.Id);
        await Steps(100);
        if (Plant("keep")) await World.SetTransformScale(_bot, Scale3.Uniform(1.3f));
        await Steps(10);
        var status = RideSeats.Inspect(ride.Id);
        var after = Size(_bot);
        Check(status.Status == RideStatus.Ended && Math.Abs(after - own) < 0.01f,
            $"mount size {F(size)}, {(way == "die" ? "the mount died" : "got off")}: ride {status.Status} ({status.Reason}), rider size {F(after)}, before the ride {F(own)}");
        if (way == "own" || Plant("keep")) await World.SetTransformScale(_bot, Scale3.Uniform(1));
        Clear();
    }

    private async Task Back(double dx)
    {
        if (_ground.X == 0 && _ground.Z == 0) _ground = Pos(_bot);  // no standing place asked for yet: the bot's own
        // no ride is asked of a dead rider: the attachment refuses it (ChildDied), which a ride sums up as Stale
        if (PlayerStates.Is(_bot, PlayerStateId.Dead))
        {
            SayHurts();
            Say("INFO", $"the bot had died; revived: {await Players.Revive(_bot, 1)}");
            await Steps(100);
        }
        Combat.Heal(_bot, 100000);
        await Clearing(Pos(_bot));
        var y = await Floor(_ground.X + dx, _ground.Z, _ground.Y, true);
        await Teleport.To(_bot, new WorldPosition(_ground.X + dx, y + 0.3, _ground.Z), new TeleportOptions { FindGround = true });
        await Steps(75);
    }

    private async Task<string> Mount(EntityId mount)
    {
        if (!World.Exists(mount)) return "gone";
        var p = Pos(mount);
        await Task.CompletedTask;
        return $"at {F(p.X)} {F(p.Y)} {F(p.Z)}, health {HealthOf(mount)}";
    }

    // the attachment a seat makes, asked for by the lab itself: its own reason, which the ride only sums up
    private async Task<string> OwnAttachment(EntityId mount)
    {
        if (Attachments.Capture(EntityRef.Of(mount)) is not { } body || Attachments.Capture(EntityRef.Of(_bot)) is not { } rider)
            return "the mount or the bot can't be captured";
        var start = Attachments.Attach(new(body, rider, AttachmentTarget.Root, new AttachmentOffset(new Vector3(0, 2, 0), Quaternion.Identity), true));
        var first = $"{start.Snapshot.Status} {start.Snapshot.Reason}";
        if (start.Handle is not { } handle) return first;
        await Steps(10);
        var later = $"{handle.Current.Status} {handle.Current.Reason}";
        handle.End();
        await Steps(50);
        return $"{first}, 10 steps later {later}";
    }

    private async Task Rides()
    {
        var started = 0;
        var asked = 0;
        foreach (var dx in new[] { 0.0, 0.0, 0.0, 0.0 })
        {
            await Back(dx);
            var me = Pos(_bot);
            var mount = await Put(MountName, await Beside(me, 3));
            await Steps(50);
            Creatures.Of(mount).AiEnabled = false;
            Combat.Heal(_bot, 100000);
            await World.SetTransformScale(mount, Scale3.Uniform(1));
            await Steps(50);
            var before = await Mount(mount);
            var ride = await BoardOn(mount, false);
            asked++;
            var ok = ride.Status == RideStatus.Active;
            if (ok) started++;
            Say("INFO", $"ride {asked} at spot {F(dx)}: {ride.Status}{(ok ? "" : $" ({ride.Reason})")}; bot {F(me.X)} {F(me.Y)} {F(me.Z)}; mount before {before}; after {await Mount(mount)}");
            if (!ok)
            {
                RideSeats.End(ride.Id);
                await Steps(100);
                Say("INFO", $"ride {asked}: the lab's own attachment on that mount: {await OwnAttachment(mount)}");
            }
            RideSeats.End(ride.Id);
            await Steps(150);
            Clear();
            await Steps(50);
        }
        if (Plant("keep")) asked++;
        Check(started == asked, $"a player gets on again and again: {started} of {asked} rides started");
        await Back(0);
    }

    private string Acting() => PlayerStates.Read(_bot)?.Action?.SequenceName ?? "";

    /// <summary>The attack key down for a second: every action the player plays in it and in the second after.</summary>
    private async Task<List<string>> Swing()
    {
        List<string> seen = [];
        var already = Acting();
        double t = 0;
        var held = Bit("PlayerInputType", "MainhandAction") | Bit("PlayerInputType", "MainhandAction_Hold");
        await Drive((i, dt) =>
        {
            _press = i == 0 ? Bit("PlayerInputType", "MainhandAction") | Bit("PlayerInputType", "MainhandAction_Tap") : t < 1.2 ? held : 0;
            var now = Acting();
            if (now.Length > 0 && now != already && !seen.Contains(now)) seen.Add(now);
            t += dt;
            return t >= 3;
        });
        return seen;
    }

    // the player's own side of the same: what a swing at a creature does, without a handler, with one that does nothing,
    // and without again
    private async Task Swings()
    {
        await Items.Give(_bot, "Weapon_T1_1H_Sword_01");
        await Steps(25);
        var home = Pos(_bot);
        EntityId foe = default;
        var hits = 0;
        using var landed = Events.On<EntityDamagedEvent>(e => { if (e.Target == foe && e.Attacker == _bot) hits++; });
        static ulong[] Counts() => Combat.Status is { } s ? [s.HitsSeen, s.HitsHeld, s.HitsReleased, s.HitsCanceled, s.RepeatHits] : [0, 0, 0, 0, 0];

        async Task<(int Hits, int Lost, ulong[] Kiln)> Round(int swings, WorldPosition at)
        {
            var was = Counts();
            hits = 0;
            var lost = 0;
            for (var i = 0; i < swings; i++)
            {
                await Teleport.To(foe, at, new TeleportOptions { FindGround = true });  // a blow pushes it away
                Combat.Heal(foe, 100000);
                await Steps(10);
                var before = Combat.TryGetHealth(foe, out var h) ? h.Current : 0;
                await Swing();
                lost += before - (Combat.TryGetHealth(foe, out h) ? h.Current : 0);
            }
            return (hits, lost, Counts().Zip(was, (now, then) => now - then).ToArray());
        }

        // the side the bot strikes to: the first one where a swing lands, asked without a handler
        WorldPosition? spot = null;
        foreach (var (x, z) in new[] { (1.0, 0.0), (-1.0, 0.0), (0.0, 1.0), (0.0, -1.0) })
        {
            WorldPosition at;
            try { at = await On(home, 1.3 * x, 1.3 * z, 0.2); }
            catch (InvalidOperationException) { continue; }
            foe = await Put(Fighter, at);
            await Steps(50);
            Creatures.Of(foe).AiEnabled = false;
            if ((await Round(2, at)).Hits > 0) { spot = at; break; }
            Clear();
        }
        if (spot is not { } where)
        {
            Say("SKIP", "a player's swing at a creature: no swing of this bot hit it even without a handler, so nothing was asked");
            return;
        }

        var bare = await Round(6, where);
        (int Hits, int Lost, ulong[] Kiln) with;
        using (Events.On<EntityHurtEvent>(_ => { }))
        {
            await Steps(5);
            with = await Round(6, where);
        }
        await Steps(5);
        var again = await Round(6, where);
        foreach (var (name, r) in new[] { ("no handler", bare), ("handler that does nothing", with), ("handler gone", again) })
            Say("INFO", $"{name}, 6 swings: {r.Hits} hit(s) landed, {r.Lost} health lost; kiln.combat saw {r.Kiln[0]}, held {r.Kiln[1]}, let {r.Kiln[2]} go, canceled {r.Kiln[3]}, {r.Kiln[4]} repeat(s)");
        var text = $"a player's swings at a creature land with a handler that does nothing as without: {bare.Hits} and {again.Hits} hit(s) without, {with.Hits} with, of 6 swings each";
        if (bare.Hits < 3 || again.Hits < 3) Say("SKIP", "a player's swing under a handler: fewer than 3 of 6 swings landed without one, nothing was asked: " + text);
        else Check(with.Hits * 2 >= Math.Min(bare.Hits, again.Hits), text);
        Clear();
    }

    private async Task Strike()
    {
        await Items.Give(_bot, "Weapon_T1_1H_Sword_01");
        await Steps(25);
        var foot = await Swing();
        Say("INFO", $"on foot the attack key plays: [{string.Join(", ", foot)}]");
        if (foot.Count == 0)
        {
            Say("SKIP", "GroundBlows: this bot can't strike even on foot, so nothing was asked");
            return;
        }
        var results = new List<(bool Ground, bool Echo, List<string> Played)>();
        foreach (var ground in new[] { false, true })
        {
            var (ride, _) = await Board(1, ground && !Plant("noblows"));
            if (ride.Status != RideStatus.Active)
            {
                Say("ERROR", $"no ride: {ride.Status}, {ride.Reason}");
                return;
            }
            var played = await Swing();
            results.Add((ground, RideSeats.Inspect(ride.Id).GroundBlows, played));
            RideSeats.End(ride.Id);
            await Steps(75);
            Clear();
        }
        var (without, with) = (results[0], results[1]);
        Say("INFO", $"seated without GroundBlows: [{string.Join(", ", without.Played)}]; with: [{string.Join(", ", with.Played)}]");
        Check(with.Echo, $"the seat reads GroundBlows back: {with.Echo}");
        if (foot.SequenceEqual(without.Played))
            Say("SKIP", $"GroundBlows strikes: the attack played the same from the saddle without it, so this bot can't tell them apart");
        else
            Check(foot.SequenceEqual(with.Played), $"with GroundBlows the rider strikes as on foot: {foot.SequenceEqual(with.Played)}");
    }

    // ---- 5: creature models ----

    private async Task Model(string what)
    {
        if (!CreatureModels.Available)
        {
            Say("SKIP", $"creature models are off: {Capabilities.Why(CreatureModels.Capability)}");
            return;
        }
        var wanted = Creatures.Template(Fighter)?.Model ?? throw new InvalidOperationException("no model to choose");
        if (what == "set")
        {
            var creature = await Put(MountName, await Beside(Pos(_bot), 4));
            await Steps(50);
            Creatures.Of(creature).AiEnabled = false;
            if (!Plant("model")) Creatures.Of(creature).Model = GameModelRef.Model(wanted);
            await Steps(25);
            var known = CreatureModels.TryGet(creature, out var info);
            Check(known && info.Chosen == GameModelRef.Model(wanted), $"the server takes another creature's model: {(known ? $"chosen {info.Chosen}, {info.State}" : "not known")}");
            _attacker = creature;
            Say("INFO", $"model {creature.Value} {wanted:D}");
        }
        else
        {
            if (!Plant("model")) Creatures.Of(_attacker).Model = GameModelRef.None;
            await Steps(25);
            var known = CreatureModels.TryGet(_attacker, out var info);
            Check(known && info.Chosen == GameModelRef.None && !Plant("model"), $"the model taken back: {(known ? $"chosen {info.Chosen}, {info.State}" : "not known")}");
            Clear();
        }
    }
}

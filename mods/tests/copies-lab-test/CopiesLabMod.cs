// SPDX-License-Identifier: MIT
// Lab only. /cl commands for drive.py beside this file, run by a lab bot. Each logs lines
// "copies-lab: PASS|FAIL|INFO|SKIP|ERROR <command> <text>" and ends with "copies-lab: END <command>".
// Words in data/plant make the mod do the wrong thing on purpose, so a check is seen to fail:
//   leave      the states are never asked for (no bone moves, no state is held)
//   nograph    the thrower's plain creature is asked in place of the one on the copy
//   nopoints   a barrel stands in for the copy whose body points are compared
//   range      the prompts get a range of 5 (6.5 m is then taken)
//   keepaggro  Aggro is not taken off (the "gone" check must fail)
//   wrongclip  the second villager is asked for another state (the "same pose" checks must fail)
//   oneidle    neither villager is asked where one should be, and the blend is held at 0 twice
//   stillclip  the copy's idle-only state is played for rock-throw (the movement check must fail)
using System.Globalization;
using Kiln;

namespace CopiesLabTest;

public sealed partial class CopiesLabMod : Mod
{
    private const string Tag = "copies-lab", Townfolk = "8f86c68d-363a-4c6f-91c9-91c35056bbeb", Vukah = "d5d05217-52dc-467a-9192-26b4f661d8d9";

    private IDisposable? _cmd;
    private HashSet<string> _plant = [];
    private string _point = "";
    private bool _busy;
    private EntityId _bot;
    private readonly List<EntityId> _spawned = [];

    public override void OnBoot(BootContext boot)
    {
        try { BootAnims(boot); }
        catch (Exception e) { Log.Info($"copies-lab: BOOT {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}"); }
    }

    public override void OnLoad()
    {
        if (Mods.Side != ModSide.Server) return;
        Directory.CreateDirectory(Context.DataDirectory);
        Looks();
        try { BootAnims(null); }
        catch (Exception e) { Note($"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}"); }
        _ = Asked();
        _cmd = Commands.Register("cl", Run, CommandPermission.Everyone, usage: "<what> [arguments]", description: "copies-lab-test (lab)");
    }

    public override void OnUnload()
    {
        _stop = true;
        _strip?.Dispose();
        Clear();
        _cmd?.Dispose();
    }

    private bool Plant(string word) => _plant.Contains(word);

    private void Run(CommandContext c)
    {
        if (!c.Source.IsPlayer || c.Count == 0 || _busy) return;
        _bot = c.Source.Player;
        _ = Go([.. c.Args]);
    }

    private bool _stop;

    // A start whose skill tree refuses a client without Kiln has no bot: the driver asks by file for what needs none.
    private async Task Asked()
    {
        var file = Path.Combine(Context.DataDirectory, "ask");
        while (!_stop)
        {
            await Context.Scheduler.NextTick();
            if (_busy || !File.Exists(file)) continue;
            var words = File.ReadAllText(file).Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
            File.Delete(file);
            if (words.Length > 0) await Go(words);
        }
    }

    private async Task Go(string[] args)
    {
        _busy = true;
        _point = args[0];
        var file = Path.Combine(Context.DataDirectory, "plant");
        _plant = File.Exists(file) ? File.ReadAllText(file).Split([' ', ',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).ToHashSet() : [];
        try
        {
            await Steps(2);
            switch (args[0])
            {
                case "ground": await Ground(); break;
                case "villager": await VillagerPoint(); break;
                case "graph": await GraphPoint(); break;
                case "points": await PointsPoint(); break;
                case "rules": RulesPoint(); break;
                case "station": await Station(); break;
                case "buffs": Buffs(); break;
                case "applybuffs": await ApplyBuffs(); break;
                case "patch": PatchPoint(); break;
                case "own": OwnPoint(); break;
                case "prompts": await Prompts(); break;
                case "aggro": await Aggro(); break;
                default: Say("ERROR", "no such command"); break;
            }
        }
        catch (Exception x) { Say("ERROR", $"{x.GetType().Name}: {x.Message.ReplaceLineEndings(" ")}"); Log.Info(x.ToString()); }
        finally
        {
            Clear();
            _idle.Clear();
            Say("END", "");
            _busy = false;
        }
    }

    private void Say(string verdict, string text) => Log.Info($"copies-lab: {verdict} {_point} {text}".TrimEnd());
    private void Info(string text) => Say("INFO", text);
    private void Check(bool ok, string text) => Say(ok ? "PASS" : "FAIL", text);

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

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private async Task<EntityId> Put(string template, WorldPosition at)
    {
        var options = new SpawnOptions { Tag = Tag, Flags = SpawnFlags.Transient };
        var e = await (Guid.TryParse(template, out var id) ? Spawn.Entity(id, at, 0, options) : Spawn.Entity(template, at, 0, options));
        _spawned.Add(e);
        return e;
    }

    // The ground round the bot has drops a body can fall into and die: a body is put where it still stands 90 steps later
    private async Task<EntityId> Stand(string template, WorldPosition home, double dx, double dz)
    {
        foreach (var (x, z) in new[] { (dx, dz), (-dx, dz), (dz, dx), (dz, -dx), (-dx, -dz), (-dz, dx), (-dz, -dx), (dx / 2, dz / 2 - 4), (-dx / 2, 4 - dz / 2) })
        {
            var at = home with { X = home.X + x, Z = home.Z + z };
            var e = await Put(template, at);
            Hold(e);
            Villagers.Of(e)?.Stay();
            await Steps(90);
            if (Standing(e, at, home.Y)) return e;
            Info($"{template} does not stay {F(x)},{F(z)} from the bot: {Where(e, at, home.Y)}");
            if (World.Exists(e)) Spawn.Destroy(e);
        }
        throw new InvalidOperationException($"no place round the bot holds {template}");
    }

    private static bool Standing(EntityId e, WorldPosition at, double level) =>
        World.Exists(e) && World.Transform(e) is { } t && Math.Abs(t.Position.Y - level) < 0.8 && at.DistanceTo(t.Position) < 1.2
        && !(Combat.TryGetHealth(e, out var h) && h.Dead);

    private static string Where(EntityId e, WorldPosition at, double level) =>
        !World.Exists(e) || World.Transform(e) is not { } t ? "gone"
        : $"{F(at.DistanceTo(t.Position))} m from where it was put, {F(t.Position.Y - level)} m above the bot's ground{(Combat.TryGetHealth(e, out var h) && h.Dead ? ", dead" : "")}";

    private void Clear()
    {
        foreach (var e in _spawned)
            if (World.Exists(e)) Spawn.Destroy(e);
        _spawned.Clear();
    }

    // the flat ground the lab stands on; the bot waits there until it stands still
    private async Task Ground()
    {
        var center = new WorldPosition(3845.25, 810, 1480.25);
        await Build.Load(Build.BoxAround(center, 24, 40, 24));
        await Steps(200);  // a new player's waking in the spawn chamber plays first
        var move = await Teleport.To(_bot, center with { Y = 770 }, new TeleportOptions { FindGround = true });
        var last = Pos(_bot);
        var still = 0;
        await Until(() =>
        {
            var p = Pos(_bot);
            still = p.DistanceTo(last) < 0.01 ? still + 1 : 0;
            last = p;
            return still >= 40;
        }, 600);
        Say(still >= 40 ? "INFO" : "ERROR", $"the bot stands at {F(last.X)} {F(last.Y)} {F(last.Z)} ({move.Ok})");
        // the ground here drops away on every side and a body put there falls and dies: levelled at the bot's feet
        var level = await Build.Flatten(BuildShape.Cylinder(last, 24, 8), last.Y);
        Say(level.Changed ? "INFO" : "ERROR", $"ground levelled round the bot: {level.CellsChanged} cells {(level.Refusal == BuildRefusal.None ? "" : level.Refusal.ToString())}");
        await Steps(150);
        Info($"the bot stands at {F(Pos(_bot).X)} {F(Pos(_bot).Y)} {F(Pos(_bot).Z)} on the levelled ground");
    }
}

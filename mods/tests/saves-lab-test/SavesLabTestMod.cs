// SPDX-License-Identifier: MIT
// Lab only: the player's extra storage for drive.py beside this file (0.2.0-dev.33.33: are a player's items ever lost or
// doubled). Every command is "sl <token> <what> ..." and ends with one kiln.log line "saves-lab-test: <token> OK <json>" or
// "saves-lab-test: <token> FAIL <why>".
//   sl <t> items <n>                 n item ids that stack, by id (the driver gives them; none are a bot's own starting items)
//   sl <t> state                     the backpack, both storages, what waits parked, and the world's save status
//   sl <t> put <bag|pouch> id:n,...  into that extra storage
//   sl <t> take <bag|pouch> id:n,... out of it, gone (the player used them)
//   sl <t> fill <first id>,...       one of each into the backpack until nothing more goes in
//   sl <t> drop <id:n>,...           those items out of the backpack, gone
//   sl <t> save                      a world save
//   sl <t> release <key> [cmd=<name>] [save] [leave=<bot id>]
//                                    Items.PlayerStorages.ReturnOrphans to the backpack, or with "cmd" the admin's own
//                                    "/playerstorage release <name> <key>" from the server console; with "save" or "leave"
//                                    the world save or the bot's logout is asked for in the same tick
//   sl <t> admin <command line>      that command run from the server console, and what it answered
//   sl <t> arm <key>                 the same release at the server's last (shutdown) save
// Every world save and, after a release, the backpack of the released-to entity at each save are logged too.
using System.Text.Json;
using Kiln;

namespace SavesLabTest;

public sealed class SavesLabTestMod : Mod
{
    private PlayerStorage? _bag, _pouch;
    private IDisposable? _cmd;
    private EntityId _watch;          // who the last release went to
    private (EntityId Player, string Key)? _armed;
    private bool _busy;

    public override void OnLoad()
    {
        if (Mods.Side != ModSide.Server) return;
        _bag = Items.RegisterPlayerStorage("bag", 64, StorageFilter.Any);
        _pouch = Items.RegisterPlayerStorage("pouch", 16, StorageFilter.Any);
        _cmd = Commands.Register("sl", Run, CommandPermission.Everyone, usage: "<token> <what> ...", description: "saves-lab-test (lab)");
        Events.On<WorldSavingEvent>(OnSaving);
        Events.On<WorldSavedEvent>(e => Say($"SAVED {e.Reason} {e.Success} {e.Revision} {e.WorldId}"));
    }

    public override void OnUnload() => _cmd?.Dispose();

    private void Say(string line) => Log.Info("saves-lab-test: " + line);

    private void OnSaving(WorldSavingEvent e)
    {
        Say($"SAVING {e.Reason} {e.Revision}");
        if (!_watch.IsNone) Say($"BACKPACK {e.Reason} {e.Revision} {Json(Stacks(Items.Read(_watch)))}");
        if (_armed is { } a && e.Reason == SaveReason.Shutdown)
        {
            _armed = null;
            Say($"ARMED-RELEASE calls {a.Key} at the shutdown save {e.Revision}");
            var task = Items.PlayerStorages.ReturnOrphans(a.Player, a.Key, OrphanTarget.Backpack);
            _watch = a.Player;
            _ = task.ContinueWith(t => Say($"ARMED-RELEASE done {(t.IsCompletedSuccessfully ? t.Result.Status + " " + t.Result.Done : "failed")} {Json(Stacks(Items.Read(a.Player)))}"),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private void Run(CommandContext c)
    {
        if (c.Args.Count < 2) throw new CommandException("sl <token> <what> ...");
        var (token, what) = (c.Args[0], c.Args[1]);
        var player = c.Source.IsPlayer ? c.Source.Player : throw new CommandException("a player's command");
        var rest = c.Args.Skip(2).ToArray();
        if (_busy) { Say($"{token} FAIL busy"); return; }
        _ = Finish(token, () => what switch
        {
            "items" => Task.FromResult<object>(ItemIds(int.Parse(rest[0]), player)),
            "state" => Task.FromResult<object>(State(player)),
            "put" => Put(player, Storage(rest[0]), Pairs(rest[1])),
            "take" => TakeFrom(Holder(player, Storage(rest[0])), Pairs(rest[1])),
            "fill" => Fill(player, rest[0].Split(',').Select(uint.Parse).ToArray()),
            "drop" => TakeFrom(player, Pairs(rest[0])),
            "save" => Save(),
            "release" => Release(player, rest),
            "admin" => Task.FromResult<object>(Console(string.Join(' ', rest))),
            "arm" => Task.FromResult<object>(Arm(player, rest[0])),
            _ => throw new ArgumentException("items | state | put | take | fill | drop | save | release | arm"),
        });
        c.Reply("started");
    }

    private async Task Finish(string token, Func<Task<object>> work)
    {
        _busy = true;
        try { Say($"{token} OK {Json(await work())}"); }
        catch (Exception e) { Say($"{token} FAIL {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}"); }
        finally { _busy = false; }
    }

    private static string Json(object? o) => JsonSerializer.Serialize(o);

    private PlayerStorage Storage(string name) => name == "bag" ? _bag! : name == "pouch" ? _pouch! : throw new ArgumentException("bag or pouch");

    private static EntityId Holder(EntityId player, PlayerStorage storage)
    {
        var holder = storage.EntityOf(player);
        return holder.IsNone ? throw new InvalidOperationException($"{storage.FullKey} is not ready: {storage.Status(player)}") : holder;
    }

    private static List<(uint Id, int Count)> Pairs(string text) =>
        text.Split(',').Select(p => p.Split(':')).Select(p => (uint.Parse(p[0]), int.Parse(p[1]))).ToList();

    /// <summary>The non-empty slots as [item id, count] pairs, or null when there is no inventory to read.</summary>
    private static List<object[]>? Stacks(InventoryContents? at) =>
        at?.Slots.Where(s => s.Count > 0).Select(s => new object[] { s.Item.Value, s.Count }).ToList();

    private static List<uint> ItemIds(int n, EntityId player)
    {
        var mine = (Items.Read(player)?.Slots ?? []).Where(s => s.Count > 0).Select(s => s.Item.Value).ToHashSet();
        return Items.All.Where(i => i.MaxStack >= 4 && !i.IsGear && !i.IsBlueprint && !mine.Contains(i.Id.Value))
            .OrderBy(i => i.Name.StartsWith("Material_", StringComparison.Ordinal) ? 0 : 1).ThenBy(i => i.Id.Value)
            .Take(n).Select(i => i.Id.Value).ToList();
    }

    private object State(EntityId player)
    {
        object One(PlayerStorage s) => new
        {
            ready = s.IsReady(player),
            status = s.Status(player).ToString(),
            stacks = Stacks(s.Read(player)),
        };
        var backpack = Items.Read(player);
        return new
        {
            backpack = Stacks(backpack),
            bag = One(_bag!),
            pouch = One(_pouch!),
            keys = Items.PlayerStorages.Of(player).Select(k => new object[] { k.FullKey, k.Status.State.ToString(), k.Status.Stacks, k.Status.Parked }).ToList(),
        };
    }

    private async Task<object> Put(EntityId player, PlayerStorage storage, List<(uint Id, int Count)> items)
    {
        var holder = Holder(player, storage);
        foreach (var (id, count) in items)
        {
            var r = await Items.Give(holder, new ItemId(id), count, options: GiveOptions.AllOrNothing);
            if (!r.Succeeded) throw new InvalidOperationException($"put {id} x{count}: {r}");
        }
        return items.Count;
    }

    private static async Task<object> TakeFrom(EntityId from, List<(uint Id, int Count)> items)
    {
        foreach (var (id, count) in items)
        {
            var r = await Items.Take(from, new ItemId(id), count);
            if (!r.Succeeded || r.Done != count) throw new InvalidOperationException($"take {id} x{count}: {r}");
        }
        return items.Count;
    }

    private static async Task<object> Fill(EntityId player, uint[] ids)
    {
        var given = new List<object[]>();
        foreach (var id in ids)
        {
            var r = await Items.Give(player, new ItemId(id), 1, options: GiveOptions.AllOrNothing);
            if (!r.Succeeded) return new { given, stopped = r.Status.ToString() };
            given.Add([id, 1]);
        }
        return new { given, stopped = "ran out of items" };
    }

    private static async Task<object> Save()
    {
        var r = await Saves.Request();
        return r.Success ? r.Revision : throw new InvalidOperationException($"revision {r.Revision}: {r.Error}");
    }

    private async Task<object> Release(EntityId player, string[] args)
    {
        var key = args[0];
        var before = Stacks(Items.Read(player));
        var name = args.FirstOrDefault(a => a.StartsWith("cmd=", StringComparison.Ordinal))?[4..];
        Task<MoveResult>? task = null;
        object? command = null;
        if (name is null) task = Items.PlayerStorages.ReturnOrphans(player, key, OrphanTarget.Backpack);
        else command = Console($"playerstorage release {name} {key}");
        _watch = player;
        foreach (var also in args.Skip(1))
        {
            if (also == "save") _ = Saves.Request();
            else if (also.StartsWith("leave=", StringComparison.Ordinal)) LabBots.Leave(int.Parse(also[6..]));
        }
        if (task is null) return new { command, before };
        var r = await task;
        return new { status = r.Status.ToString(), done = r.Done, stacks = r.Stacks, before, after = Stacks(Items.Read(player)) };
    }

    private static object Console(string line)
    {
        var r = Commands.Execute(CommandSource.Console, line);
        return new { ok = r.Ok, error = r.Error, output = r.Output };
    }

    private object Arm(EntityId player, string key)
    {
        _armed = (player, key);
        return "armed";
    }
}

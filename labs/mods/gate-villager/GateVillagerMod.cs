// SPDX-License-Identifier: MIT
// Does a villager do what a mod asks of it, and when it does not, does anybody know why? In 0.2.0-dev.33.33's own lab one stood still for about
// 45 s while its request only said "Waiting": it was busy with an action of the game's own, and nothing told so.
//   villagers ask <n> <s>   puts up to n townsfolk round the player and asks each for an attack of this mod: as soon as it has an action of the
//                           game's own, or when s seconds went by without one
// Each request is one line ASKED { n, asked_s, busy, refused, end, waited_s, silent_s, busy_with, reason }: when it was asked, whether it was busy
// then, how the request ended, how long it waited (it is given up after 10 s), for how much of that at a stretch Kiln gave no reason, and which
// action of the game's own the villager had then. At the end DONE, or FAILED and why.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Kiln;

namespace GateVillager;

public sealed class GateVillagerMod : Mod
{
    private const string Townsfolk = "8f86c68d-363a-4c6f-91c9-91c35056bbeb", State = "shout", Sequence = "gate-shout";
    private const string Clip = "b198a7fe-6893-47a9-84d9-4a39518513d1", Like = "SM_Attack_Sword_Shield_FullBody/Attack_Sword_Shield_01";  // the game's own
    private const double LongestS = 10, ActionS = 1.5;
    private static readonly (double X, double Z)[] Round = [(3, 0), (-3, 0), (0, 3), (0, -3), (5, 5), (-5, 5), (5, -5), (-5, -5)];

    public override void OnBoot(BootContext boot)
    {
        var r = PlayerAnimStates.Define(new(State, Clip, Like) { Villagers = true });
        Log.Info($"BOOT the state: {r.Status} {r.Reason}");
        if (!ActorAnimations.DefineSequence(boot, Sequence, PlayerAnimStates.GuidOf(Context.Info.Id, State), TimeSpan.FromSeconds(ActionS)))
            Log.Info("BOOT the action was not declared");
    }

    public override void OnLoad() => Commands.Register("villagers", c =>
    {
        if (c.Count != 3 || c.Args[0] != "ask" || !c.Source.IsPlayer) throw new CommandException("villagers ask <n> <s>, by a player");
        _ = Run(c.Source.Player, int.Parse(c.Args[1], CultureInfo.InvariantCulture), double.Parse(c.Args[2], CultureInfo.InvariantCulture));
    }, CommandPermission.Everyone, "ask <n> <s>", "lab: asks villagers for an action");

    private async Task Run(EntityId player, int most, double patience)
    {
        List<EntityId> villagers = [];
        try
        {
            var gone = await Stand(World.Position(player) ?? throw new InvalidOperationException("the player stands nowhere"), villagers);
            if (villagers.Count == 0) throw new InvalidOperationException($"no place beside the player holds a townsfolk: {gone}");
            await Task.WhenAll(villagers.Take(most).Select((v, i) => Ask(v, i + 1, patience)));
            Log.Info("DONE");
        }
        catch (Exception e) { Log.Info($"FAILED {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}"); }
        finally
        {
            foreach (var v in villagers.Where(World.Exists)) Spawn.Destroy(v);
        }
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    /// <summary>Townsfolk on ground that holds them: round the place where players appear there are drops. Gives where the others went.</summary>
    private async Task<string> Stand(WorldPosition home, List<EntityId> standing)
    {
        List<(EntityId Who, WorldPosition At)> put = [];
        foreach (var (x, z) in Round)
        {
            var at = home with { X = home.X + x, Z = home.Z + z };
            var e = await Spawn.Entity(new Guid(Townsfolk), at, 0, new SpawnOptions { Tag = "gate-villager", Flags = SpawnFlags.Transient });
            Villagers.Of(e)?.Stay();
            put.Add((e, at));
        }
        await Steps(60);
        List<string> gone = [];
        foreach (var (e, at) in put)
        {
            var p = World.Exists(e) ? World.Position(e) : null;
            if (p is { } now && Math.Abs(now.Y - home.Y) < 0.8 && at.DistanceTo(now) < 4) { standing.Add(e); continue; }
            gone.Add(p is { } far ? string.Create(CultureInfo.InvariantCulture, $"by {far.X - at.X:0.0} {far.Y - at.Y:0.0} {far.Z - at.Z:0.0}") : "gone");
            if (p is not null) Spawn.Destroy(e);
        }
        return string.Join(", ", gone);
    }

    private async Task Ask(EntityId villager, int n, double patience)
    {
        var life = Stopwatch.StartNew();
        while (Own(villager).Length == 0 && life.Elapsed.TotalSeconds < patience && World.Exists(villager)) await Steps(3);
        if (!World.Exists(villager)) return;  // something killed it: it was not asked
        double asked = Math.Round(life.Elapsed.TotalSeconds, 1);
        var had = Own(villager);
        var request = ActorAnimations.Play(villager, Sequence);
        if (request.Lease is not { } lease)
        {
            Log.Info("ASKED " + new JsonObject { ["n"] = n, ["asked_s"] = asked, ["busy"] = had.Length > 0, ["refused"] = request.Reason ?? "without a reason" }.ToJsonString());
            return;
        }
        var watch = Stopwatch.StartNew();
        double waited = 0, silent = 0, since = 0;
        string busy = had, reason = "";
        while (lease.Status is AnimationPlaybackStatus.Waiting or AnimationPlaybackStatus.Playing && watch.Elapsed.TotalSeconds < LongestS)
        {
            await Steps(1);
            var now = watch.Elapsed.TotalSeconds;
            if (lease.Status != AnimationPlaybackStatus.Waiting) { since = now; continue; }
            waited = now;
            var own = Own(villager);
            if (own.Length > 0) busy = own;
            if (lease.Reason is { Length: > 0 } why) (reason, since) = (why, now);
            silent = Math.Max(silent, now - since);
        }
        Log.Info("ASKED " + new JsonObject
        {
            ["n"] = n, ["asked_s"] = asked, ["busy"] = had.Length > 0, ["refused"] = null, ["end"] = lease.Status.ToString(), ["waited_s"] = Math.Round(waited, 1), ["silent_s"] = Math.Round(silent, 1),
            ["busy_with"] = busy, ["reason"] = reason,
        }.ToJsonString());
        ActorAnimations.Release(lease);
        await Steps(10);
    }

    /// <summary>The action of the game's own that the villager is busy with, as its number, or "".</summary>
    private static string Own(EntityId villager)
    {
        if (Reflected.Component(villager, "Actor") is not { } actor) return "";
        var flags = $"{actor["currentAction.playbackContext.state"]}";
        var number = actor["sequenceRuntimeId.sequenceId"] is ReflectedValue whole ? Convert.ToHexString(whole.Bytes) : $"{actor["sequenceRuntimeId.sequenceId"]}";
        return number.Trim('0').Length > 0 && flags is not ("" or "0") ? $"{number} ({flags})" : "";
    }
}

// SPDX-License-Identifier: MIT
// Does a villager do what a mod asks of it, and when it does not, does anybody know why? In 0.2.0-dev.33.33's own lab one stood still for about
// 45 s while its request only said "Waiting": it was busy with an action of the game's own, and nothing told so.
//   villagers ask <n>   puts a townsfolk beside the player and asks it n times for an attack of this mod, one after the other
// Each request is one line ASKED { n, refused, end, waited_s, silent_s, busy_with, reason }: how the request ended, how long it waited, for how
// much of that at a stretch Kiln gave no reason, and which action of the game's own the villager had then. At the end DONE, or FAILED and why.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Kiln;

namespace GateVillager;

public sealed class GateVillagerMod : Mod
{
    private const string Townsfolk = "8f86c68d-363a-4c6f-91c9-91c35056bbeb", State = "shout", Sequence = "gate-shout";
    private const string Clip = "b198a7fe-6893-47a9-84d9-4a39518513d1", Like = "SM_Attack_Sword_Shield_FullBody/Attack_Sword_Shield_01";  // the game's own
    private const double LongestS = 60, ActionS = 1.5;

    public override void OnBoot(BootContext boot)
    {
        var r = PlayerAnimStates.Define(new(State, Clip, Like) { Villagers = true });
        Log.Info($"BOOT the state: {r.Status} {r.Reason}");
        if (!ActorAnimations.DefineSequence(boot, Sequence, PlayerAnimStates.GuidOf(Context.Info.Id, State), TimeSpan.FromSeconds(ActionS)))
            Log.Info("BOOT the action was not declared");
    }

    public override void OnLoad() => Commands.Register("villagers", c =>
    {
        if (c.Count != 2 || c.Args[0] != "ask" || !c.Source.IsPlayer) throw new CommandException("villagers ask <n>, by a player");
        _ = Run(c.Source.Player, int.Parse(c.Args[1], CultureInfo.InvariantCulture));
    }, CommandPermission.Everyone, "ask <n>", "lab: asks a villager for an action");

    private async Task Run(EntityId player, int times)
    {
        var villager = EntityId.None;
        try
        {
            villager = await Stand(World.Position(player) ?? throw new InvalidOperationException("the player stands nowhere"));
            for (var n = 1; n <= times; n++) await Ask(villager, n);
            Log.Info("DONE");
        }
        catch (Exception e) { Log.Info($"FAILED {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}"); }
        finally
        {
            if (!villager.IsNone && World.Exists(villager)) Spawn.Destroy(villager);
        }
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    /// <summary>A townsfolk on ground that holds it: round the place where players appear there are drops.</summary>
    private async Task<EntityId> Stand(WorldPosition home)
    {
        foreach (var (x, z) in new[] { (3, 0), (-3, 0), (0, 3), (0, -3), (5, 5), (-5, 5), (5, -5), (-5, -5) })
        {
            var at = home with { X = home.X + x, Z = home.Z + z };
            var e = await Spawn.Entity(new Guid(Townsfolk), at, 0, new SpawnOptions { Tag = "gate-villager", Flags = SpawnFlags.Transient });
            Villagers.Of(e)?.Stay();
            await Steps(60);
            if (World.Exists(e) && World.Position(e) is { } p && Math.Abs(p.Y - home.Y) < 0.8 && at.DistanceTo(p) < 1.2) return e;
            if (World.Exists(e)) Spawn.Destroy(e);
        }
        throw new InvalidOperationException("no place beside the player holds a townsfolk");
    }

    private async Task Ask(EntityId villager, int n)
    {
        var request = ActorAnimations.Play(villager, Sequence);
        if (request.Lease is not { } lease)
        {
            Log.Info("ASKED " + new JsonObject { ["n"] = n, ["refused"] = request.Reason ?? "without a reason" }.ToJsonString());
            return;
        }
        var watch = Stopwatch.StartNew();
        double waited = 0, silent = 0, since = 0;
        string busy = "", reason = "";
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
            ["n"] = n, ["refused"] = null, ["end"] = lease.Status.ToString(), ["waited_s"] = Math.Round(waited, 1), ["silent_s"] = Math.Round(silent, 1),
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

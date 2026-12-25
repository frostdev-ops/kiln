// SPDX-License-Identifier: MIT
// Villager states, the game graphs copied with states of their own, and how a body on the server moves in them: the
// positions of the graph's slots in ServerAnimationGraphSlotComponent, and the state the graph is asked for.
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kiln;

namespace CopiesLabTest;

public sealed partial class CopiesLabMod
{
    private const string VillagerGraph = "402df515-5965-4b01-a17b-17d482a91af4", VukahGraph = "6d44ec65-6ae2-405f-9f62-12a10d721eb7";
    private const string GraphField = "AnimationGraphResourceComponent2.animationGraph";

    // clips of the game for the player's skeleton, without root motion
    private const string Slash = "b198a7fe-6893-47a9-84d9-4a39518513d1", Guard = "263941ec-3361-42b0-96e2-35a29f22224b",
        Parry = "199d1e7e-41b3-4888-b83f-5d2ce1b0b2da", Cast = "8320fa69-4658-463e-aed9-40bfeb41b514";

    private sealed record Anim(string Sequence, Guid State, bool Villager, string What);
    private readonly Dictionary<string, Anim> _anims = [];
    private readonly Dictionary<string, Guid> _graphs = [];

    private void Note(string line) => Log.Info($"copies-lab: BOOT {line}");

    private JsonElement? Cooked(string mod, string name)
    {
        var file = Path.Combine(Path.GetDirectoryName(Context.Info.Directory.TrimEnd('/', '\\'))!, mod, "assets", "cooked", name + ".graph.json");
        if (mod == Context.Info.Id) file = Path.Combine(Context.Info.Directory, "assets", "cooked", name + ".graph.json");
        if (!File.Exists(file)) { Note($"no cooked file {name}.graph.json of {mod}"); return null; }
        using var d = JsonDocument.Parse(File.ReadAllText(file));
        _graphs[name] = d.RootElement.GetProperty("guid").GetGuid();
        return d.RootElement.Clone();
    }

    /// <summary>OnBoot runs on an instance of its own: it declares (<paramref name="boot"/>), and the running mod reads the
    /// same names and cooked files again, declaring nothing (null).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void BootAnims(BootContext? boot)
    {
        // each on its own: one refusal or missing member leaves the others standing
        void Try(string what, Action act)
        {
            try { act(); }
            catch (Exception e) { Note($"{what}: {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}"); }
        }

        void Declare(string name, Guid state, bool villager, string what, double seconds, bool timed = false)
        {
            var sequence = "cl-" + name;
            if (boot is not null && !(timed ? ActorAnimations.DefineTimedSequence(boot, sequence, state, TimeSpan.FromSeconds(seconds))
                    : ActorAnimations.DefineSequence(boot, sequence, state, TimeSpan.FromSeconds(seconds))))
                Note($"sequence {sequence} was not declared");
            _anims[name] = new Anim(sequence, state, villager, what);
        }

        Try("villager states", () => VillagerStates(boot, Declare));
        Try("the pack's state", () =>
        {
            if (Cooked("copies-lab-village", "village402") is { } pack)
                Declare("packwave", pack.GetProperty("states").GetProperty("packwave").GetProperty("guid").GetGuid(), true,
                    "the state of the mod that replaces 402df515", 2);
        });
        Try("thrower", () =>
        {
            if (Cooked(Context.Info.Id, "thrower") is not { } thrower) return;
            var states = thrower.GetProperty("states");
            Declare("throw", states.GetProperty("rock-throw").GetProperty("guid").GetGuid(), false, "rock-throw on the Vukah copy", 2);
            Declare("still", states.GetProperty("still").GetProperty("guid").GetGuid(), false, "a state whose clip is only the idle", 2);
        });
        Try("village copy", () =>
        {
            if (Cooked(Context.Info.Id, "villagecopy") is { } copy)
                Declare("cheer", copy.GetProperty("states").GetProperty("cheer").GetProperty("guid").GetGuid(), true,
                    "the added state on the villagers' copy", 2);
        });
        Try("lid", () => Cooked(Context.Info.Id, "lid"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void VillagerStates(BootContext? boot, Action<string, Guid, bool, string, double, bool> declare)
    {
        var mod = Context.Info.Id;
        void State(PlayerAnimState s, string what, double seconds)
        {
            var guid = PlayerAnimStates.GuidOf(mod, s.Name);
            if (boot is not null)
            {
                var r = PlayerAnimStates.Define(s);
                Note($"define {s.Name}: {r.Status} {r.Reason}");
                if (r.Guid != Guid.Empty && r.Guid != guid) Note($"{s.Name}: its GUID is {r.Guid}, not GuidOf's {guid}");
            }
            declare(s.Name, guid, true, what, seconds, false);
        }

        void Pose(PlayerAnimPose p, string what, double seconds)
        {
            var guid = PlayerAnimStates.GuidOf(mod, p.Name);
            if (boot is not null)
            {
                var r = PlayerAnimStates.DefinePlayerPose(boot, p);
                Note($"define {p.Name}: {r.Status} {r.Reason}");
                if (r.Guid != Guid.Empty && r.Guid != guid) Note($"{p.Name}: its GUID is {r.Guid}, not GuidOf's {guid}");
            }
            declare(p.Name, guid, true, what, seconds, p.Timed);
        }

        State(new("warshout", Slash, "SM_Attack_Sword_Shield_FullBody/Attack_Sword_Shield_01") { Villagers = true }, "a mod's attack", 1.5);
        State(new("highguard", Guard, "Block_FullBody") { Villagers = true, Loop = true }, "a mod's block", 2);
        Pose(new("kneel") { Clip = Parry, Villagers = true }, "a mod's pose", 2);
        Pose(new("lean")
        {
            Blend = new PlayerAnimBlend { Input = "cl-lean", Clips = new Dictionary<string, string> { ["0"] = Parry, ["1"] = Guard }, Smoothing = -1 },
            Villagers = true,
        }, "a blended pose", 6);
        Pose(new("clocked") { Clip = Guard, Timed = true, Villagers = true }, "a timed pose", 2);
        Pose(new("stride") { Clip = Parry, Sync = true, Villagers = true }, "a sync pose", 2);
        // a staff's overlay: no state for a villager (the check that a refusal is seen)
        State(new("staffcast", Cast, "SM_Staff_Overlay/Staff_Cast_F_Shoot") { Villagers = true }, "a state villagers can't have", 1);
    }

    // ---- reading a body ----

    // A pose as the distance between every two of the body's animation slots, so it does not matter where the body stands
    // or which way it faces (slot places are read relative to its origin and turn with it)
    private static float[]? Bones(EntityId e)
    {
        var b = World.ReadBytes(e, "ServerAnimationGraphSlotComponent");
        if (b == null || b.Length < 0x20 + 48) return null;
        var n = (b.Length - 0x20) / 48;
        var p = new float[n * 3];
        for (var s = 0; s < n; s++)
            for (var r = 0; r < 3; r++) p[s * 3 + r] = BitConverter.ToSingle(b, 0x20 + s * 48 + (9 + r) * 4);
        var apart = new float[n * (n - 1) / 2];
        var k = 0;
        for (var i = 0; i < n; i++)
            for (var j = i + 1; j < n; j++)
                apart[k++] = MathF.Sqrt((p[i * 3] - p[j * 3]) * (p[i * 3] - p[j * 3]) + (p[i * 3 + 1] - p[j * 3 + 1]) * (p[i * 3 + 1] - p[j * 3 + 1]) + (p[i * 3 + 2] - p[j * 3 + 2]) * (p[i * 3 + 2] - p[j * 3 + 2]));
        return apart;
    }

    private static uint StateNow(EntityId e)
    {
        try { return ActorAnimations.GraphStateOf(e) is { } s ? Convert.ToUInt32(s) : 0; }
        catch (Exception) { return 0; }
    }

    private static float[] Read(EntityId e) => Bones(e) ?? throw new InvalidOperationException($"{e} has no animation slots on the server");

    /// <summary>The distance between two slots that is farthest from every value it had in any of
    /// <paramref name="seen"/>: how far, metres.</summary>
    private static double Away(List<float[]> seen, float[] now)
    {
        var far = 0.0;
        for (var i = 0; i < now.Length; i++)
        {
            var near = double.MaxValue;
            foreach (var p in seen) near = Math.Min(near, Math.Abs(now[i] - p[i]));
            far = Math.Max(far, near);
        }
        return far;
    }

    private readonly Dictionary<EntityId, List<float[]>> _idle = [];

    private async Task Snapshots(EntityId e, List<float[]> into, int steps)
    {
        for (var i = 0; i < steps; i++)
        {
            await Steps(1);
            into.Add(Read(e));
        }
    }

    /// <summary>Everything this body's idle was seen to do (450 snapshots at first, 90 more each time), and how far the
    /// newest 90 were from all the ones before them.</summary>
    private async Task<(List<float[]> seen, double noise)> Rest(EntityId e)
    {
        if (!_idle.TryGetValue(e, out var seen))
        {
            seen = _idle[e] = [];
            await Snapshots(e, seen, 450);
        }
        var fresh = new List<float[]>();
        await Snapshots(e, fresh, 90);
        var noise = fresh.Max(f => Away(seen, f));
        seen.AddRange(fresh);
        return (seen.ToList(), noise);
    }

    private static double Floor(double noise) => Math.Max(0.08, noise * 2);

    private sealed record Played(bool Ok, string? Refused, int Asked, double Moved, double After, string Ends, bool StillAsked, double Noise);

    /// <summary>Plays one sequence and watches the body until it is over, then a while after. The rest it is measured
    /// against is read just before.</summary>
    private async Task<Played> Play(EntityId e, Anim a, int steps = 100)
    {
        var id = PlayerAnimStates.IdOf(a.State);
        var (seen, noise) = await Rest(e);
        if (Plant("leave")) return new(true, null, 0, 0, 0, "planted: not asked for", false, noise);
        await Until(() => Free(e), 900);
        var request = ActorAnimations.Play(e, a.Sequence);
        if (!request.Ok) return new(false, request.Reason, 0, 0, 0, "", false, noise);
        var asked = 0;
        var moved = 0.0;
        for (var i = 0; i < steps; i++)
        {
            await Steps(1);
            if (StateNow(e) == id) asked++;
            if (Bones(e) is { } now) moved = Math.Max(moved, Away(seen, now));
        }
        var lease = request.Lease!;
        var ends = $"{lease.Status} {lease.Reason}".Trim();
        ActorAnimations.Release(lease);
        await Steps(90);
        var after = double.MaxValue;
        for (var i = 0; i < 60; i++)
        {
            await Steps(1);
            if (Bones(e) is { } now) after = Math.Min(after, Away(seen, now));
        }
        return new(true, null, asked, moved, after, ends, StateNow(e) == id, noise);
    }

    private void Judge(string name, Anim a, Played p)
    {
        var floor = Floor(p.Noise);
        if (!p.Ok) { Check(false, $"{name} ({a.What}): refused: {p.Refused}"); return; }
        Check(p.Asked > 0, $"{name} ({a.What}): the graph was asked for its id on {p.Asked} steps; the lease ended {p.Ends}");
        Check(p.Moved > floor, $"{name}: a distance between two slots got {F(p.Moved)} m from everywhere the idle had it (the idle itself gets {F(p.Noise)} m, so more than {F(floor)} m counts)");
        Check(!p.StillAsked && p.After < floor, $"{name}: after it the body is back to {F(p.After)} m of the idle and the graph {(p.StillAsked ? "STILL asks for it" : "asks for it no more")}");
    }

    // the same measure on something that must read as not moved: the check above can fail
    private void NotMoved(string what, Played p) =>
        Check(p.Ok && p.Moved <= Floor(p.Noise),
            $"control: {what} reads as not moved: {(p.Ok ? $"{F(p.Moved)} m, not over {F(Floor(p.Noise))} m (asked on {p.Asked} steps)" : $"it could not be asked: {p.Refused}")}");

    // (no 33.33 type in a signature: the class has to load on the release before)
    private static string Said(bool? b) => b is null ? "no graph" : b.Value ? "yes" : "no";

    private void Hold(EntityId e)
    {
        try { Creatures.Of(e).AiEnabled = false; }
        catch (Exception x) { Info($"{e}: no AI switch: {x.Message.ReplaceLineEndings(" ")}"); }
    }

    // ---- two bodies side by side: something the idle can't give ----

    /// <summary>How much the distance between two slots differs from one body to the other, at most, metres.</summary>
    private static double Apart(float[] a, float[] b)
    {
        var far = 0.0;
        for (var i = 0; i < a.Length && i < b.Length; i++) far = Math.Max(far, Math.Abs(a[i] - b[i]));
        return far;
    }

    private sealed record Paired(bool Clean, string? Refused, double Median, double Worst, string Given, string Detail);

    // a townsfolk plays actions of its own now and then and a request waits for them (Watch): is it between two of them?
    private static bool Free(EntityId e) => Field(e, "Actor", "currentAction.playbackContext.state") == "0";

    /// <summary>Asks both bodies in the same step (null: left idle), each with the lean number it is given held, and
    /// compares them step by step once the state has blended in. A try counts only if every request was taken up and not
    /// interrupted and a body left idle played nothing of its own.</summary>
    private async Task<Paired> Pair(EntityId one, EntityId two, Anim? first, Anim? second, float? held1 = null, float? held2 = null)
    {
        var input = ActorAnimations.GraphInputId("cl-lean");
        var lost = new List<string>();
        while (true)
        {
            await Until(() => Free(one) && Free(two), 900);
            var plays = new List<AnimationLease>();
            var holds = new List<AnimationLease>();
            string? refused = null;
            foreach (var (body, anim, value) in new[] { (one, first, held1), (two, second, held2) })
            {
                if (anim is null || Plant("leave")) continue;
                var request = ActorAnimations.Play(body, anim.Sequence);
                if (request.Lease is { } l) plays.Add(l);
                if (!request.Ok) refused = request.Reason;
                if (value is not { } x) continue;
                var hold = ActorAnimations.HoldGraphInput(body, input, x);
                if (hold.Lease is { } h) holds.Add(h);
                else refused = hold.Reason;
            }
            var idle = new[] { (body: one, anim: first), (body: two, anim: second) }.Where(p => p.anim is null).Select(p => p.body).ToArray();
            await Steps(12);
            var clean = plays.All(l => l.Status == AnimationPlaybackStatus.Playing);
            var mine = new List<float[]>();
            var theirs = new List<float[]>();
            var given = "";
            for (var i = 0; i < 16; i++)
            {
                await Steps(1);
                mine.Add(Read(one));
                theirs.Add(Read(two));
                if (i == 0) given = $"{ActorAnimations.GraphInputOf(one, input)} {ActorAnimations.GraphInputOf(two, input)}";
                clean &= plays.All(l => l.Status is AnimationPlaybackStatus.Playing or AnimationPlaybackStatus.Completed) && idle.All(Free);
            }
            var ends = string.Join(' ', plays.Select(l => l.Status));
            var busy = $"{Busy(one)} | {Busy(two)}";
            foreach (var h in holds) ActorAnimations.Release(h);
            foreach (var l in plays) ActorAnimations.Release(l);
            await Steps(90);
            if (!clean && refused is null && lost.Count < 14) { lost.Add($"[{ends}]"); continue; }
            var seen = mine.Select((m, i) => Apart(m, theirs[i])).ToList();
            var steps = string.Join(' ', seen.Select(F));
            // the same snapshots with one body taken up to four steps later: the best of them
            var shift = Enumerable.Range(-4, 9).Select(by => (by, median: Enumerable.Range(4, 8).Select(i => Apart(mine[i], theirs[i + by])).Order().ElementAt(4)))
                .MinBy(x => x.median);
            seen.Sort();
            return new(clean, refused, seen[seen.Count / 2], seen[^1], given,
                $"{lost.Count} tries thrown away {string.Join(' ', lost.Take(4))}, leases [{ends}], steps [{steps}], best with a shift of {shift.by} steps {F(shift.median)}, at the end {busy}");
        }
    }

    // a villager's idle shifts too much to tell a pose from it, so: asked of both, they hold one pose; asked of one, not
    private async Task SideBySide(EntityId v, EntityId w, string name, Anim a, Anim? wrong)
    {
        var both = await Pair(v, w, a, Plant("wrongclip") && wrong is not null ? wrong : a);
        var one = await Pair(v, w, Plant("oneidle") ? null : a, null);
        var none = await Pair(v, w, null, null);
        Info($"{name}: two villagers differ by (metres between two slots; median, worst of 16 steps): both asked {F(both.Median)} {F(both.Worst)}, one asked {F(one.Median)} {F(one.Worst)}, neither {F(none.Median)} {F(none.Worst)}");
        foreach (var (which, pair) in new[] { ("both asked", both), ("one asked", one), ("neither", none) })
            Info($"{name}, {which}: {pair.Detail}");
        if (!both.Clean || !one.Clean) { Say("SKIP", $"{name}: the two were never both free for a whole try"); return; }
        Check(both.Refused is null && both.Median <= 0.05, $"{name}: two villagers asked for it hold the same pose: {F(both.Median)} m apart ({both.Refused})");
        Check(one.Refused is null && one.Median > 0.1 && one.Median > both.Median * 3, $"{name}: one asked for it and one left idle do not: {F(one.Median)} m apart ({one.Refused})");
        // two bodies also agree while they play a sequence the graph has no state for, so agreeing alone shows no clip
        await Differ(v, w, name, a, _anims.GetValueOrDefault("staffcast"), "a sequence the villagers' graph has no state for");
        await Differ(v, w, name, a, wrong, "a state with another clip");
    }

    private async Task Differ(EntityId v, EntityId w, string name, Anim a, Anim? other, string what)
    {
        if (other is null) { Check(false, $"{name}: no sequence to hold against it ({what})"); return; }
        var pair = await Pair(v, w, a, Plant("wrongclip") ? a : other);
        Info($"{name} on one and {what} on the other: {F(pair.Median)} m apart (worst {F(pair.Worst)}); {pair.Detail}");
        if (!pair.Clean) Say("SKIP", $"{name} against {what}: the two were never both free for a whole try");
        else Check(pair.Refused is null && pair.Median > 0.1, $"{name}: the body shows it, not {what}: {F(pair.Median)} m between the two ({pair.Refused})");
    }

    private void JudgeAsked(string name, Anim a, Played p)
    {
        var floor = Floor(p.Noise);
        if (!p.Ok) { Check(false, $"{name} ({a.What}): refused: {p.Refused}"); return; }
        Check(p.Asked > 0, $"{name} ({a.What}): the graph was asked for its id on {p.Asked} steps; the lease ended {p.Ends}");
        Info($"{name}: a distance between two slots got {F(p.Moved)} m from everywhere its own idle had it (the idle itself gets {F(p.Noise)} m)");
        Check(!p.StillAsked && p.After < floor, $"{name}: after it the body is back to {F(p.After)} m of the idle and the graph {(p.StillAsked ? "STILL asks for it" : "asks for it no more")}");
    }

    // ---- why a request waits ----

    private static string Field(EntityId e, string component, string path)
    {
        try
        {
            if (Reflected.Component(e, component) is not { } c) return "no " + component;
            return c[path] is ReflectedValue whole ? Convert.ToHexString(whole.Bytes) : $"{c[path]}";
        }
        catch (Exception x) { return x.GetType().Name; }
    }

    // the four things a sequence request waits on (ActorSequencePlayback.TickSequence, playback.cpp sequence_frame): an
    // action sequence running, a ranged weapon that is not holstered, an input nothing has taken, a body that can't be read
    private static string Busy(EntityId e) =>
        $"action flags {Field(e, "Actor", "currentAction.playbackContext.state")} sequence {Field(e, "Actor", "sequenceRuntimeId.sequenceId")}, " +
        $"state flags {Field(e, "Actor", "currentState")}, ranged weapon {Field(e, "RangedWeapon", "stateMachine.currentState")}, " +
        $"input waiting {Field(e, "ActorInput", "triggerContext.sequenceRuntimeId.sequenceId")}, graph asked for {StateNow(e)}";

    /// <summary>One request on a townsfolk that has only just been put down, with what the body is busy with, a line at
    /// every change, until it plays or about a minute and a half is over.</summary>
    private async Task Watch(EntityId e, Anim a)
    {
        var request = ActorAnimations.Play(e, a.Sequence);
        Info($"watch {e}: asked on the step it was found standing: ok {request.Ok} \"{request.Reason}\"");
        var said = "";
        var last = Read(e);
        var still = 0;
        for (var i = 0; i < 1800; i++)
        {
            await Steps(1);
            var now = Read(e);
            still = Apart(last, now) > 0.0005 ? 0 : still + 1;
            last = now;
            var line = $"request {request.Lease?.Status} \"{request.Lease?.Reason}\", body {(still > 30 ? "has not moved for over 30 steps" : "moves")}, {Busy(e)}";
            if (line != said || i % 150 == 149) Info($"watch {e} step {i}: {line}");
            said = line;
            if (request.Lease?.Status != AnimationPlaybackStatus.Waiting && i > 90) break;
        }
        if (request.Lease is { } l) ActorAnimations.Release(l);
        await Steps(90);
        Info($"watch {e} after letting go: {Busy(e)}");
    }

    // ---- the villagers ----

    private async Task VillagerPoint()
    {
        var info = PlayerAnimStates.AnimationGraph(new Guid(VillagerGraph));
        Info($"the villagers' graph: {PlayerAnimStates.VillagerGraph}, hash {PlayerAnimStates.VillagerGraphHash}, served from {info?.Source} {info?.Mod}");
        Check(PlayerAnimStates.VillagerGraph == PlayerAnimGraphState.Merged, $"the villagers' graph is Merged (it is {PlayerAnimStates.VillagerGraph})");
        // Kiln's merge into a mod's copy says Source Kiln with that mod's name (AnimationGraphInfo)
        Check(info is { Source: AnimationGraphSource.Kiln, Mod: "copies-lab-village" },
            $"402df515 is served from the copy of the mod that replaces it, with the other mods' states merged in ({info?.Source} {info?.Mod})");
        foreach (var name in new[] { "warshout", "highguard", "kneel", "lean", "clocked", "stride" })
        {
            var f = PlayerAnimStates.Find(Context.Info.Id, name);
            var id = f?.Id ?? 0;
            Check(f is { VillagerStatus: PlayerAnimStateStatus.Live } && PlayerAnimStates.VillagerEnters(id),
                $"{name}: the player's graph {f?.Status}, the villagers' {f?.VillagerStatus} {f?.VillagerReason}; the villagers' graph compares its id: {PlayerAnimStates.VillagerEnters(id)}");
        }
        var staff = PlayerAnimStates.Find(Context.Info.Id, "staffcast");
        Check(staff is { Status: PlayerAnimStateStatus.Live } && staff.VillagerStatus != PlayerAnimStateStatus.Live && staff.VillagerReason.Length > 0 && !PlayerAnimStates.VillagerEnters(staff.Id),
            $"staffcast is live for players and refused for villagers only, with a reason: {staff?.Status}, villagers {staff?.VillagerStatus} \"{staff?.VillagerReason}\"");
        if (_anims.TryGetValue("packwave", out var pw))
        {
            var id = PlayerAnimStates.IdOf(pw.State);
            Check(PlayerAnimStates.VillagerEnters(id), $"the merged graph still enters the replacing mod's own state (packwave): {PlayerAnimStates.VillagerEnters(id)}");
        }
        else Check(false, "the replacing mod's state is not declared (see the boot lines)");

        var home = Pos(_bot);
        var v = await Stand(Townfolk, home, 14, 0);
        if (_anims.TryGetValue("warshout", out var early)) await Watch(v, early);
        await Steps(120);
        var (first, noise) = await Rest(v);
        Info($"a townfolk {v}: {first[0].Length} pairs of slots, the idle gets {F(noise)} m from itself, plays {Villagers.Of(v)?.AnimationGraph}");
        // a second townfolk of the same template is taken away at once, so: a clone of it, on the same graph
        var w = await Stand("CL_Townfolk_Twin", home, 14, 3);
        if (_anims.TryGetValue("warshout", out var late)) await Watch(w, late);
        await Steps(120);
        Check(Villagers.Of(w)?.AnimationGraph is { } twin && twin.Graph == new Guid(VillagerGraph), $"the second townfolk is on the same graph: {Villagers.Of(w)?.AnimationGraph?.Graph}");
        var names = new[] { "warshout", "highguard", "kneel", "clocked", "stride", "packwave" };
        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i];
            if (!_anims.TryGetValue(name, out var a)) { Check(false, $"{name}: no sequence"); continue; }
            JudgeAsked(name, a, await Play(v, a));
            await SideBySide(v, w, name, a, _anims.GetValueOrDefault(name is "kneel" or "stride" ? "highguard" : "kneel"));
        }
        if (_anims.TryGetValue("staffcast", out var no))
        {
            var both = await Pair(v, w, no, no);
            var one = await Pair(v, w, no, null);
            Info($"staffcast, which the villagers' graph has no state for: both asked {F(both.Median)} m apart, one asked and one idle {F(one.Median)} m ({one.Refused})");
        }
        else Check(false, "staffcast: no sequence");

        // the blend: two villagers asked for it in the same step, each held at its own value (a hold stays until let go)
        if (_anims.TryGetValue("lean", out var lean))
        {
            var right = Plant("leave") || Plant("oneidle") ? 0f : 1f;
            var same = await Pair(v, w, lean, lean, 0, 0);
            var ends = await Pair(v, w, lean, lean, 0, right);
            Info($"lean on two villagers, metres between two slots (median, worst of 16 steps): both held at 0 {F(same.Median)} {F(same.Worst)}, held at 0 and at {right} {F(ends.Median)} {F(ends.Worst)}");
            Info($"lean, 0 and 0: {same.Detail}");
            Info($"lean, 0 and {right}: {ends.Detail}");
            if (!same.Clean || !ends.Clean) Say("SKIP", "lean: the two were never both free for a whole try");
            else
            {
                Check(same.Refused is null && same.Given == "0 0" && ends.Given == $"0 {right}", $"the two villagers' graphs are given the numbers held: {same.Given} and {ends.Given} ({same.Refused}{ends.Refused})");
                var needs = Math.Max(0.05, same.Median * 3);
                Check(same.Median <= 0.05, $"two villagers leaning at the same value hold the same pose: {F(same.Median)} m apart");
                Check(ends.Median > needs, $"the blend's two ends differ: {F(ends.Median)} m between a villager held at 0 and one at 1 (more than {F(needs)} m counts)");
            }
        }

        // templates pointed elsewhere
        var copy = await Stand("CL_Townfolk_Copy", home, 14, -3);
        await Steps(150);
        var copyGraph = Villagers.Of(copy)?.AnimationGraph;
        Info($"CL_Townfolk_Copy plays {copyGraph}");
        if (_anims.TryGetValue("warshout", out var shout))
        {
            var id = PlayerAnimStates.IdOf(shout.State);
            var g = _graphs.TryGetValue("villagecopy", out var cg) ? PlayerAnimStates.AnimationGraph(cg) : null;
            Check(g is not null && !g.Enters(id), $"the copy under its own guid does not get another state for villagers: it enters warshout: {Said(g?.Enters(id))}");
            var p = await Play(copy, shout, 60);
            Info($"warshout asked of the copy's villager: ok {p.Ok}, \"{p.Refused}\", moved {F(p.Moved)} m (idle {F(p.Noise)} m)");
        }
        var bench = await Put("Craftingstation_Carpenter_Workbench", home with { Z = home.Z + 14 });
        await Steps(30);
        if (_anims.TryGetValue("warshout", out var s2))
        {
            var request = ActorAnimations.Play(bench, s2.Sequence);
            Check(!request.Ok && !string.IsNullOrEmpty(request.Reason), $"asked of a body with no graph it is refused with a text: \"{request.Reason}\"");
            if (request.Ok) ActorAnimations.Release(request.Lease!);
        }
    }

    // ---- the copied graphs ----

    private async Task GraphPoint()
    {
        if (!_graphs.TryGetValue("thrower", out var thrower) || !_anims.TryGetValue("throw", out var a))
        {
            Check(false, "the cooked graph of the thrower is not there");
            return;
        }
        var id = PlayerAnimStates.IdOf(a.State);
        var info = PlayerAnimStates.AnimationGraph(thrower);
        Check(info is not null && info.Enters(id), $"the Vukah copy {thrower} is served ({info?.Source} {info?.Mod}) and compares rock-throw's id: {Said(info?.Enters(id))}");
        var game = PlayerAnimStates.AnimationGraph(new Guid(VukahGraph));
        Check(game is not null && !game.Enters(id), $"the game's Vukah graph is untouched: it does not ({Said(game?.Enters(id))})");
        var named = Content.Templates.Get("CL_Vukah_Thrower")?.GetJson(GraphField)?.ToJsonString();
        Check(named?.Contains(thrower.ToString(), StringComparison.OrdinalIgnoreCase) == true, $"CL_Vukah_Thrower's graph is the copy: {named}");
        var none = Content.Templates.Get("CL_Vukah_NoGraph")?.GetJson(GraphField)?.ToJsonString();
        Check(none?.Contains(VukahGraph, StringComparison.OrdinalIgnoreCase) == true, $"a rule naming a graph nothing has leaves the game's: CL_Vukah_NoGraph has {none}");
        if (_graphs.TryGetValue("villagecopy", out var cg) && _anims.TryGetValue("cheer", out var cheer))
        {
            var g = PlayerAnimStates.AnimationGraph(cg);
            var move = PlayerAnimStates.FindGameStates("Block_FullBody").SelectMany(s => s.Ids).ToList();
            var has = move.Count(i => g?.Enters(i) == true);
            Check(g is not null && g.Enters(PlayerAnimStates.IdOf(cheer.State)), $"the villagers' copy enters its added state: {Said(g?.Enters(PlayerAnimStates.IdOf(cheer.State)))}");
            Info($"the villagers' copy compares {has} of {move.Count} id(s) of Kiln's Block_FullBody move; VillagerEnters: {move.Count(PlayerAnimStates.VillagerEnters)}");
        }

        var home = Pos(_bot);
        var copy = await Stand(Plant("nograph") ? Vukah : "CL_Vukah_Thrower", home, 12, -12);
        await Steps(90);
        var at = Pos(copy);
        await Rest(copy);
        Info($"the copy before its throw: {Where(copy, at, home.Y)}");
        _anims.TryGetValue("still", out var still);
        // planted "stillclip": the idle-only state stands in for rock-throw, so the movement check is seen to fail
        var thrown = Plant("stillclip") && still is not null ? still : a;
        Judge("rock-throw on the copy", thrown, await Play(copy, thrown, 130));
        // spawned after the throws, well away: a rock thrown at its neighbour would end it
        var plain = await Stand(Vukah, home, 16, 14);
        await Steps(90);
        NotMoved("the same asked of a Vukah on the game's graph", await Play(plain, a, 130));
        if (still is not null)
        {
            var held = await Play(copy, still, 130);
            Check(info?.Enters(PlayerAnimStates.IdOf(still.State)) == true && held.Asked > 0,
                $"the copy also compares its idle-only state's id and is asked for it on {held.Asked} steps");
            NotMoved("a state of the copy whose clip is only the idle", held);
        }
        else Check(false, "the idle-only state: no sequence");

        // a villager on the copy of the villagers' graph
        if (_anims.TryGetValue("cheer", out var c))
        {
            var v = await Stand("CL_Townfolk_Copy", home, 14, 0);
            await Steps(150);
            Judge("cheer on a villager of the copy", c, await Play(v, c));
        }
        Info($"the lid's copy (a state entered from one state only): {(_graphs.TryGetValue("lid", out var lid) ? $"{lid} served: {PlayerAnimStates.AnimationGraph(lid) is not null}" : "not cooked")}");
    }
}

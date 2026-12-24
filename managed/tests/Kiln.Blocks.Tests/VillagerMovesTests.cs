// SPDX-License-Identifier: MIT
// Villager combat's move sets (Kiln.Creatures' VillagerMoves): the table's own consistency, the arsenal each style writes, and when a
// style's moves can play (kiln.playeranim's villager merge, through the seams; no native table).
using Kiln;
using Xunit;

namespace Kiln.Blocks.Tests;

[Collection("VillagerMoves")]
public sealed class VillagerMovesTests : IDisposable
{
    private readonly Func<PlayerAnimGraphState> _graph = VillagerMoves.Graph;
    private readonly Func<uint, bool> _enters = VillagerMoves.Enters;
    private readonly Func<string> _why = VillagerMoves.GraphWhy;
    private readonly Func<Guid, ArsenalSpec, string, Guid> _write = VillagerMoves.Write;

    public void Dispose()
    {
        VillagerMoves.Graph = _graph;
        VillagerMoves.Enters = _enters;
        VillagerMoves.GraphWhy = _why;
        VillagerMoves.Write = _write;
        VillagerMoves.Reset();
    }

    [Fact]
    public void KeysAreTheFightStylesInOrder()
    {
        // VillagerFightStyle's order and kiln.content's kStyles (villagercombat.hpp), as blocks write them
        Assert.Equal(["unarmed", "swordAndShield", "greatsword", "hammer", "dualDaggers"], VillagerMoves.Keys);
        Assert.Equal(VillagerMoves.Keys, VillagerMoves.Styles.Select(s => s.Key));
        for (var i = 0; i < VillagerMoves.Styles.Count; i++)
        {
            Assert.Equal(i, VillagerMoves.Styles[i].Index);
            Assert.Same(VillagerMoves.Styles[i], VillagerMoves.At(i));
        }
        Assert.Null(VillagerMoves.At(5));
        Assert.Same(VillagerMoves.Styles[1], VillagerMoves.Find("SWORDANDSHIELD"));
        Assert.Null(VillagerMoves.Find("bow"));
    }

    [Fact]
    public void TheTableHoldsTogether()
    {
        // the state ids the villager graph compares, as the merge's tests and the game's graph have them
        var ids = VillagerMoves.Styles.SelectMany(s => s.Moves.Select(m => (s.Key, m.State, m.StateId))).ToList();
        Assert.Contains(("swordAndShield", "Attack_Sword_Shield_01", 0x4fc657a1u), ids);
        Assert.Contains(("unarmed", "Attack_Unarmed_01", 0xca3c2e97u), ids);
        Assert.Contains(("greatsword", "Attack_Greatsword_01", 0x0cbeab7fu), ids);
        Assert.Contains(("hammer", "Attack_Hammer_OverHead_01", 0xb1cf5055u), ids);
        Assert.Contains(("dualDaggers", "Attack_Dual_Daggers_01", 0x7547f718u), ids);
        foreach (var s in VillagerMoves.Styles)
        {
            Assert.InRange(s.Moves.Count, 2, 32);  // an arsenal holds at most 32 attacks
            Assert.Equal(s.Moves.Count, s.Moves.Select(m => m.Name).Distinct().Count());
            Assert.Equal(s.Moves.Count, s.Moves.Select(m => m.Sequence).Distinct().Count());
            Assert.All(s.Moves, m => Assert.NotEqual(Guid.Empty, m.Sequence));
            Assert.True(s.Moves.Count(m => m.Heavy) <= 1);
        }
        Assert.Equal(VillagerMoves.Styles.Count, VillagerMoves.Styles.Select(s => s.Arsenal).Distinct().Count());
        // the poses' weapon set (keen::PrimaryAnimationSet) and the graph input value the game writes for it
        Assert.Equal([0, 1, 8, 4, 3], VillagerMoves.Styles.Select(s => (int)s.PrimaryAnimationSet));
        Assert.Equal([0x72b9b21eu, 0xf60ba591u, 0x5d873232u, 0xb9dc0386u, 0xb36ce9c0u], VillagerMoves.Styles.Select(s => s.AnimationSetId));
        // which styles land with no tag, and that the carried tags cover every tagged move once
        Assert.Equal([true, false, false, false, true], VillagerMoves.Styles.Select(s => s.Plain));
        foreach (var m in VillagerMoves.Styles.SelectMany(s => s.Moves).Where(m => m.Tags.Count > 0))
            Assert.Equal(1, m.Tags.Count(VillagerMoves.CarryTags.Contains));
    }

    [Fact]
    public void ArsenalIdsAreFixed()
    {
        // released ids never change: UUIDv5 of kiln:arsenal:villager-<key> in Kiln.Blocks' namespace
        Assert.Equal(["2b287e28-f4d0-5a3f-b311-811c148df6e5", "f9ae3d34-a279-5a72-b1a6-edfe22fcce7c", "2763091e-bcd0-5558-828e-e9f560b8e09f",
                      "6aaebd95-2115-58c5-a645-b66ee37c4691", "fe92126c-0efd-597d-a2fe-a67a00fd11ae"], VillagerMoves.Styles.Select(s => s.Arsenal.ToString()));
    }

    [Fact]
    public void TheSpecIsThePlayersMoves()
    {
        var s = VillagerMoves.Find("dualDaggers")!;
        var spec = VillagerMoves.Spec(s);
        Assert.Null(spec.From);
        Assert.Empty(spec.Rules);
        Assert.Equal(s.Moves.Select(m => m.Sequence), spec.Attacks.Select(a => a.Sequence!.Value));
        Assert.Equal(["villager-dualDaggers-stab-1", "villager-dualDaggers-stab-2", "villager-dualDaggers-stab-3", "villager-dualDaggers-heavy"],
            spec.Attacks.Select(a => a.Name));
        var light = spec.Attacks[0];
        Assert.Equal(["Normal", "Retaliate", "CounterAttack"], light.Style);
        Assert.Equal((0.0, 2.0, 3.0), (light.MinRange!.Value, light.MaxRange!.Value, light.Threat!.Value));
        var heavy = spec.Attacks[^1];
        Assert.Equal(["Normal"], heavy.Style);
        Assert.Equal((2.5, 5.0), (heavy.MaxRange!.Value, heavy.Threat!.Value));
        Assert.All(spec.Attacks, a => Assert.Equal(["NeedsTurn"], a.Flags));
    }

    [Fact]
    public void WhyNotFollowsTheVillagerGraph()
    {
        VillagerMoves.GraphWhy = () => "anim.villager_states is unavailable: off";
        VillagerMoves.Graph = () => PlayerAnimGraphState.Untouched;
        Assert.Contains("no villager combat body", VillagerMoves.WhyNot("unarmed"));
        VillagerMoves.Graph = () => PlayerAnimGraphState.Off;
        Assert.Contains("anim.villager_states is unavailable", VillagerMoves.WhyNot("unarmed"));
        VillagerMoves.Graph = () => PlayerAnimGraphState.Merged;
        var entered = VillagerMoves.Styles.SelectMany(s => s.Moves).Select(m => m.StateId).ToHashSet();
        VillagerMoves.Enters = entered.Contains;
        Assert.All(Landing, k => Assert.Null(VillagerMoves.WhyNot(k)));
        entered.Remove(VillagerMoves.Find("dualDaggers")!.Moves[1].StateId);
        Assert.Contains("Attack_Dual_Daggers_02", VillagerMoves.WhyNot("dualDaggers"));
        Assert.Null(VillagerMoves.WhyNot("swordAndShield"));
        Assert.Contains("not a fight style", VillagerMoves.WhyNot("bow"));
        // the graph one villager uses: the villagers' own one with Kiln's merge or the game's is judged as above
        var villagers = new AnimationGraphInfo(PlayerAnimStates.VillagerGraphId, AnimationGraphSource.Kiln, "", "879f3c947c7cb635");
        Assert.Null(VillagerMoves.WhyNot("swordAndShield", villagers));
        // another graph, or a mod's in its place, is judged by itself, and every state it lacks is named
        var entersIn = VillagerMoves.EntersIn;
        try
        {
            VillagerMoves.EntersIn = (_, _) => false;
            var why = VillagerMoves.WhyNot("swordAndShield", villagers with { Source = AnimationGraphSource.Mod, Mod = "othermod" });
            Assert.StartsWith("othermod's villager graph does not enter ", why);
            foreach (var state in new[] { "Attack_Sword_Shield_01", "Attack_Sword_Shield_02", "Attack_Sword_Shield_03" }) Assert.Contains(state, why);
            Assert.DoesNotContain("Attack_Heavy", why);  // its hits need a tag: not one of the moves that would be used
        }
        finally { VillagerMoves.EntersIn = entersIn; }
    }

    [Fact]
    public void ArsenalIsWrittenOnceAndRefusedWhenItCannotPlay()
    {
        var writes = new List<(Guid, ArsenalSpec)>();
        VillagerMoves.Write = (id, spec, _) => { writes.Add((id, spec)); return id; };
        VillagerMoves.Graph = () => PlayerAnimGraphState.Merged;
        VillagerMoves.Enters = _ => true;
        var sword = VillagerMoves.Find("swordAndShield")!;
        Assert.Equal(sword.Arsenal, VillagerMoves.Arsenal("swordAndShield"));
        Assert.Equal(sword.Arsenal, VillagerMoves.Arsenal("swordAndShield"));
        Assert.Single(writes);
        Assert.Equal(3, writes[0].Item2.Attacks.Count);  // the three slashes: the heavy blow needs a weapon tag
        VillagerMoves.Graph = () => PlayerAnimGraphState.Untouched;
        var e = Assert.Throws<InvalidOperationException>(() => VillagerMoves.Arsenal("unarmed"));
        Assert.Contains("no villager combat body", e.Message);
        Assert.Single(writes);
    }

    /// <summary>The styles whose arsenal has moves that land on a villager in this build.</summary>
    private static readonly string[] Landing = ["unarmed", "swordAndShield", "dualDaggers"];

    [Fact]
    public void NoMoveSwingsWithoutLanding()
    {
        // a hit that needs the player's weapon tag never lands on a villager (he carries none): such a move is left out of the
        // arsenal, and a style with no other move is refused with the reason
        VillagerMoves.Graph = () => PlayerAnimGraphState.Merged;
        VillagerMoves.Enters = _ => true;
        foreach (var s in VillagerMoves.Styles)
        {
            var attacks = VillagerMoves.Spec(s).Attacks;
            Assert.All(attacks, a => Assert.Empty(s.Moves.Single(m => m.Sequence == a.Sequence).Tags));
            if (Landing.Contains(s.Key))
            {
                Assert.Null(VillagerMoves.WhyNot(s.Key));
                Assert.NotEmpty(attacks);
            }
            else
            {
                Assert.Contains("weapon tag", VillagerMoves.WhyNot(s.Key));
                Assert.Throws<InvalidOperationException>(() => VillagerMoves.Arsenal(s.Key));
            }
        }
        Assert.Equal(["villager-swordAndShield-slash-1", "villager-swordAndShield-slash-2", "villager-swordAndShield-slash-3"],
            VillagerMoves.Spec(VillagerMoves.Find("swordAndShield")!).Attacks.Select(a => a.Name));
    }

    [Fact]
    public void EveryStyleKeepsItsOwnArsenal()
    {
        // Arsenals.DefineFor replaces what the same owner and source wrote: a fake with that rule, every style asked for in turn
        var live = new Dictionary<string, Guid>();
        VillagerMoves.Write = (id, spec, source) => { live[source] = id; return id; };
        VillagerMoves.Graph = () => PlayerAnimGraphState.Merged;
        VillagerMoves.Enters = _ => true;
        var asked = VillagerMoves.Keys.Where(k => VillagerMoves.WhyNot(k) is null).Select(VillagerMoves.Arsenal).ToList();
        Assert.True(asked.Count >= 2);
        Assert.Equal(asked.OrderBy(g => g), live.Values.OrderBy(g => g));
        Assert.All(live.Keys, k => Assert.StartsWith(VillagerMoves.OwnerName + "/", k));
    }
}

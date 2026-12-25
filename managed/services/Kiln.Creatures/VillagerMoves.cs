// SPDX-License-Identifier: MIT
// Villager combat's move sets (since 0.2.0-dev.31.33; docs/kiln/services/villager-moves.md, evidence docs/re/villager-combat.md §4.5): one
// arsenal per fight style, made of the player's own attack sequences, for a villager whose animation graph got the player's combat
// machines (kiln.playeranim's villager merge, capability anim.villager_states). Internal: the contract VillagerCombat (Fight, Order)
// uses to give a fighting villager the arsenal of his style (per entity, CreatureRef.Arsenal). Kiln owns the arsenals (owner
// "kiln:villager-moves"); they are defined on the first ask in a process and never removed.
//
// The table is the game's data, picked by out/vc-anim/scripts/pick_moves.py from a lab's own server files (Steam 26430253): for each
// attack state of a style, among the player's sequences that enter only that state, those with an impact that needs no skill, then
// those whose impacts need no entity tag, then the fewest tagged events, then the lowest GUID.
namespace Kiln;

/// <summary>Villager combat's move sets: per fight style, the player's attack sequences as one arsenal Kiln owns. The contract
/// between kiln.playeranim's villager merge (the graph) and <c>VillagerCombat</c> (the orders). Styles are keyed by their camelCase name,
/// as blocks write them, in <c>VillagerFightStyle</c>'s order (<see cref="Keys"/>).</summary>
internal static class VillagerMoves
{
    /// <summary>The arsenals' owner (synthetic: no mod; nothing unloads them).</summary>
    internal const string OwnerName = "kiln:villager-moves";

    /// <summary><c>VillagerFightStyle</c>'s members in its order, as blocks write them: <c>Keys[(int)style]</c>.</summary>
    internal static readonly IReadOnlyList<string> Keys = ["unarmed", "swordAndShield", "greatsword", "hammer", "dualDaggers"];

    /// <summary>One attack: the player's sequence, the state of the player's graph it enters (its GUID, as the sequence's
    /// SetAnimationEvent names it), and the entity tags its hits need (any one of them; empty: none).</summary>
    internal sealed record Move(string Name, string State, Guid StateGuid, Guid Sequence, bool Heavy, IReadOnlyList<Guid> Tags)
    {
        /// <summary>What the villager graph compares: FNV-1a-32 of the state GUID's bytes (<see cref="PlayerAnimStates.IdOf"/>).</summary>
        public uint StateId => PlayerAnimStates.IdOf(StateGuid);
    }

    /// <summary>One style: its moves, how far they reach (the arsenal's maxRange), and the <c>keen::PrimaryAnimationSet</c> the
    /// player's poses pick by (EquipmentAnimationSets.primaryAnimationSet; graph input 0x6287fe46 = <see cref="AnimationSetId"/>).</summary>
    internal sealed record Style(string Key, int Index, double Reach, byte PrimaryAnimationSet, uint AnimationSetId, IReadOnlyList<Move> Moves)
    {
        /// <summary>The arsenal's fixed GUID: <c>UUIDv5(kiln:arsenal:villager-&lt;key&gt;)</c>.</summary>
        public Guid Arsenal => RuleIds.Derive("kiln", "arsenal", "villager-" + Key);

        /// <summary>Whether every move's hits land without an entity tag on the villager.</summary>
        public bool Plain => Moves.All(m => m.Tags.Count == 0);

        /// <summary>The moves whose hits land on a villager in this build (no entity tag needed): the arsenal's attacks. A move whose
        /// hits need a tag would swing and never land, so it is left out until bodies carry <see cref="CarryTags"/>.</summary>
        public IReadOnlyList<Move> Landing => Moves.Where(m => m.Tags.Count == 0).ToList();
    }

    private static readonly Guid TagSharpA = new("816abee0-4376-4b91-9bca-b77c062580dc"), TagSharpB = new("f4e499fe-84d0-4a59-8907-53af471ae2a7");
    private static readonly Guid TagBluntA = new("20106134-e3c7-4128-8d6c-28b7d5d9bfb2"), TagBluntB = new("7c353e00-a12a-415b-8c2e-22f8df93ef1e");
    private static readonly Guid TagBluntC = new("7a2e5813-b440-42e3-82d0-d47031272b91");
    private static readonly Guid[] None = [];

    private static Move M(string name, string state, string stateGuid, string sequence, bool heavy = false, params Guid[] tags) =>
        new(name, state, new Guid(stateGuid), new Guid(sequence), heavy, tags.Length == 0 ? None : tags);

    /// <summary>The five styles, in <see cref="Keys"/>' order.</summary>
    internal static readonly IReadOnlyList<Style> Styles =
    [
        new("unarmed", 0, 1.8, 0, 0x72b9b21e,
        [
            M("jab", "Attack_Unarmed_01", "04096de9-ce9e-44d8-806b-5516faacb063", "06cb777d-8ee2-4e2c-bb2b-c5626cc01b9e"),
            M("cross", "Attack_Unarmed_02", "f0e20bbb-069f-4395-ac7b-1372a447548e", "48b37391-19a1-4081-b54a-7cb930fbaed0"),
        ]),
        new("swordAndShield", 1, 2.5, 1, 0xf60ba591,
        [
            M("slash-1", "Attack_Sword_Shield_01", "262a4e5e-2ea8-4fae-b056-6c9e11eda962", "112a4431-5148-4931-94f9-1d5a1328a533"),
            M("slash-2", "Attack_Sword_Shield_02", "f39d82b4-e023-4408-a43b-746317bf83bc", "226f76d4-3684-4d23-ae71-fe8fe2fc38cc"),
            M("slash-3", "Attack_Sword_Shield_03", "1f376e62-734d-430d-b50c-d96cbab386ce", "2cd0ab98-4fa8-4d53-9e6a-75942deb471d"),
            M("heavy", "Attack_Heavy", "4bc37c31-7f0f-45d0-9d11-8689740249c0", "565411c6-b057-4997-ae4e-f95e9e0ff48a", true, TagBluntA, TagBluntC, TagBluntB),
        ]),
        new("greatsword", 2, 3.0, 8, 0x5d873232,
        [
            M("swing-1", "Attack_Greatsword_01", "11101aa4-8bbb-4f89-bad6-0ae8cd5d2601", "9121c278-846e-41da-abab-fada409f1bb4", false, TagSharpA, TagSharpB),
            M("swing-2", "Attack_Greatsword_02", "ba7bb74e-ac69-43a0-916b-05cc9353fcfa", "50813e0e-188f-434c-8e9c-7ca1ae2f08e3", false, TagSharpA, TagSharpB),
            M("swing-3", "Attack_Greatsword_03", "cc07d2e3-3831-4489-893d-3d89f40677db", "cdbf252e-08d3-4354-8387-09ecbb0b75df", false, TagSharpA, TagSharpB),
            M("heavy", "Attack_Greatsword_Heavy", "30c8d4c5-5927-47ec-84b1-c00d32c7f35d", "d8952f71-29a9-4932-874f-b229baeed9d6", true, TagSharpA, TagSharpB),
        ]),
        new("hammer", 3, 3.0, 4, 0xb9dc0386,
        [
            M("overhead-1", "Attack_Hammer_OverHead_01", "b8375ab8-867d-4a01-8057-280240bf5b9c", "3124f90d-d0e0-4fa8-8d0c-ce12a8065331", false, TagBluntA, TagBluntB),
            M("overhead-2", "Attack_Hammer_OverHead_02", "ff2503aa-8479-4acb-a948-f11198c33758", "e0c9702f-b97a-4cd0-8bc2-6783a9634dad", false, TagBluntA, TagBluntB),
            M("whirl", "Attack_Hammer_Whirl_01", "8132c6e1-4e8d-437a-a4b8-2e340bfff25a", "1cb69792-d508-4a64-9c7a-3c9b2e1fedc7", false, TagBluntA, TagBluntB),
            M("heavy", "Attack_Heavy_01", "ce87b843-2e94-4c5f-ac22-fccd2a0dc39f", "a4940d4c-f02d-4e96-845d-37d2724fe881", true, TagBluntA, TagBluntB),
        ]),
        new("dualDaggers", 4, 2.0, 3, 0xb36ce9c0,
        [
            M("stab-1", "Attack_Dual_Daggers_01", "1dab29cd-26b9-489a-a6c5-e644c646312c", "47936af4-cd31-4d07-b6a3-b091d5951c86"),
            M("stab-2", "Attack_Dual_Daggers_02", "da93ef35-1ed5-44f9-ac46-99c2e47a6277", "c5e42bca-4b40-4263-a2f9-a15ff75158b3"),
            M("stab-3", "Attack_Dual_Daggers_03", "dc2d27b4-7a15-4aff-888f-c4a8f7800b15", "297229b2-92c1-4f72-ac18-93e5c9d2da08"),
            M("heavy", "Attack_Heavy", "c5359dae-c917-43ec-b648-d70e92d95f95", "c1f2877e-5e00-4544-8fdf-50bc843ed34a", true),
        ]),
    ];

    /// <summary>The entity tags a villager needs for every style's tagged hits to land, one per group (the player's weapons set
    /// them while their item sequences play; a villager has none of his own). With both, each tagged hit lands once.</summary>
    internal static readonly IReadOnlyList<Guid> CarryTags = [TagSharpB, TagBluntA];

    /// <summary>The style of a key (camelCase, any case), or null.</summary>
    internal static Style? Find(string key) => Styles.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>The style at <c>(int)VillagerFightStyle</c>, or null.</summary>
    internal static Style? At(int index) => index >= 0 && index < Styles.Count ? Styles[index] : null;

    // Seams for tests: the villager graph's merge (kiln.playeranim) and the arsenal writer (Kiln.Creatures' Arsenals).
    internal static Func<PlayerAnimGraphState> Graph = () => PlayerAnimStates.VillagerGraph;
    internal static Func<uint, bool> Enters = PlayerAnimStates.VillagerEnters;
    internal static Func<string> GraphWhy = () => Capabilities.Why(PlayerAnimStates.VillagerCapability);
    /// <summary>The graph a villager's template names (a data rule can change it): (true, its GUID, or null without one);
    /// (false, null): that cannot be told here.</summary>
    internal static Func<EntityId, (bool Known, Guid? Graph)> TemplateGraph = static e => (ActorAnimations.TemplateGraph(e, out var g), g);
    internal static Func<Guid, AnimationGraphInfo?> GraphInfo = PlayerAnimStates.AnimationGraph;
    /// <summary>The graph one villager really uses, as this side serves it; null: it has none, or it cannot be told or read
    /// (<see cref="WhyNotOn"/> says which).</summary>
    internal static AnimationGraphInfo? GraphOfVillager(EntityId e) => TemplateGraph(e).Graph is { } g ? GraphInfo(g) : null;
    /// <summary>Whether a graph enters a state; null: it is served and cannot be read (its bytes do not decode here).</summary>
    internal static Func<AnimationGraphInfo, uint, bool?> EntersIn = static (g, id) => PlayerAnimStates.GraphEntersOrUnknown(g.Graph, id);
    internal static Action<string> Say = static text => RegistryReads.LogOnce(LogLevel.Warn, text);
    // The source names the style: Arsenals.DefineFor replaces what the same owner and source wrote before, so one source for every
    // style would remove the first style's arsenal when the second is written.
    internal static Func<Guid, ArsenalSpec, string, Guid> Write = (id, spec, source) =>
        Arsenals.DefineFor(id, spec, Creatures.OwnerKey.Named(OwnerName), "kiln", source).Id;

    /// <summary>The source of a style's arsenal under <see cref="OwnerName"/>: <c>kiln:villager-moves/&lt;key&gt;</c>, one per style.</summary>
    internal static string SourceOf(Style s) => OwnerName + "/" + s.Key;

    /// <summary>Why <paramref name="key"/>'s moves cannot play on a villager in this process, or null when they can: the style has moves
    /// that land (greatsword and hammer have none in this build: their hits need a weapon tag), and the villager graph holds the player's
    /// combat machines and enters the state of each of them. <paramref name="graph"/> is the graph one villager really uses
    /// (<see cref="GraphOfVillager"/>): when it is not the villagers' graph, or a mod serves its own in its place, that graph is
    /// judged and the states it lacks are named (one that is served and cannot be read refuses nothing, and kiln.log says so
    /// once); without one (null) the villagers' graph is judged, so for one villager ask
    /// <see cref="WhyNotOn"/>, which knows why there is none. Any thread.</summary>
    internal static string? WhyNot(string key, AnimationGraphInfo? graph = null)
    {
        var s = Find(key);
        if (s is null) return $"\"{key}\" is not a fight style ({string.Join(", ", Keys)})";
        if (s.Landing.Count == 0)
            return $"{s.Key}'s moves cannot land on a villager in this build: each of its hits needs the player's weapon tag " +
                   "(keen::ItemSequence.sequenceEntityTag), which a villager's body does not carry yet";
        if (graph is not null && Own(graph))
        {
            if (s.Landing.Any(m => EntersIn(graph, m.StateId) is null)) return Unsure(Unreadable(graph.Graph));
            var missing = s.Landing.Where(m => EntersIn(graph, m.StateId) == false).Select(m => $"{m.State} (0x{m.StateId:x8})").Distinct().ToList();
            return missing.Count == 0 ? null
                : $"{graph.DisplayName} does not enter {string.Join(", ", missing)}: the moves of {s.Key} would not play";
        }
        var g = Graph();
        if (g == PlayerAnimGraphState.Untouched)
            return "the villager graph is the game's own in this start (no villager combat body was made): it has no combat moves";
        if (g != PlayerAnimGraphState.Merged) return $"the villager graph has no combat moves: {GraphWhy()}";
        foreach (var m in s.Landing)
            if (!Enters(m.StateId))
                return $"the villager graph does not enter {m.State} (0x{m.StateId:x8}), the state of {s.Key}'s {m.Name}: the game's graphs changed";
        return null;
    }

    /// <summary>Why <paramref name="key"/>'s moves cannot play on this villager, or null when they can: <see cref="WhyNot"/> with the
    /// graph he uses. No graph on his template is a reason of its own: he would stand still. Where Kiln cannot tell which graph
    /// that is (capability creatures.animation) or cannot read it, nothing is refused for it and kiln.log says so once.</summary>
    [TickThreadOnly]
    internal static string? WhyNotOn(EntityId villager, string key)
    {
        if (Find(key) is not { Landing.Count: > 0 }) return WhyNot(key);
        var (known, graph) = TemplateGraph(villager);
        if (!known) return Unsure(Untold);
        if (graph is not { } g) return $"this villager's template has no animation graph: the moves of {key} would not play";
        if (GraphInfo(g) is { } info) return WhyNot(key, info);
        return g == PlayerAnimStates.VillagerGraphId ? WhyNot(key) : Unsure(Unreadable(g));
    }

    /// <summary>What one villager's graph enters, for a use with no order to refuse (the downed poses): his template's graph,
    /// judged as <see cref="WhyNot"/> judges it. Null: his template names no graph. Where Kiln cannot tell or read it, the
    /// villagers' graph is judged.</summary>
    [TickThreadOnly]
    internal static Func<uint, bool>? EnteredBy(EntityId villager)
    {
        var (known, graph) = TemplateGraph(villager);
        AnimationGraphInfo? info = null;
        if (!known) Unsure(Untold);
        else if (graph is not { } g) return null;
        else if ((info = GraphInfo(g)) is null && g != PlayerAnimStates.VillagerGraphId) Unsure(Unreadable(g));
        var merged = Graph() == PlayerAnimGraphState.Merged;
        if (info is null || !Own(info)) return id => merged && Enters(id);
        return id =>
        {
            if (EntersIn(info, id) is { } enters) return enters;
            Unsure(Unreadable(info.Graph));
            return merged && Enters(id);
        };
    }

    // A villager's own graph is asked when it is not the villagers' graph, or a mod serves its own in its place.
    private static bool Own(AnimationGraphInfo g) => g.Graph != PlayerAnimStates.VillagerGraphId || g.Source == AnimationGraphSource.Mod;

    private const string Untold = "cannot tell which animation graph a villager's template names";

    private static string Unreadable(Guid graph) => $"the animation graph {graph:D} that a villager's template names cannot be read here";

    private static string? Unsure(string what)
    {
        Say($"villager combat: {what}. Nothing is refused for that: a villager who then fights without moving has a graph " +
            "without the player's combat states");
        return null;
    }

    /// <summary>The arsenal of a style: what <c>EnemyArsenalReference.arsenal</c> of a fighting villager is set to. Attacks in the
    /// moves' order, only the moves that land (<see cref="Style.Landing"/>), names "villager-&lt;key&gt;-&lt;move&gt;"; the light ones in
    /// Normal, Retaliate and CounterAttack, the heavy one in Normal with more threat and half a metre more reach. No rules: the brain's
    /// tuning premade does the rest.</summary>
    internal static ArsenalSpec Spec(Style s) => new()
    {
        Attacks = s.Landing.Select(m => new ArsenalAttack
        {
            Name = $"villager-{s.Key}-{m.Name}",
            Sequence = m.Sequence,
            Style = m.Heavy ? ["Normal"] : ["Normal", "Retaliate", "CounterAttack"],
            Chance = 1,
            Threat = m.Heavy ? 5 : 3,
            MinRange = 0,
            MaxRange = m.Heavy ? s.Reach + 0.5 : s.Reach,
            Flags = ["NeedsTurn"],
        }).ToList(),
    };

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Guid> Written = new(StringComparer.Ordinal);

    /// <summary>The GUID of <paramref name="key"/>'s arsenal, written the first time it is asked for in this process (server, tick
    /// thread: <c>VillagerCombat.Fight</c> and <c>Order</c> call it). Throws <see cref="InvalidOperationException"/> with
    /// <see cref="WhyNot"/> when the style's moves cannot play here; the arsenal writer's own exceptions pass through.</summary>
    [TickThreadOnly]
    internal static Guid Arsenal(string key)
    {
        if (WhyNot(key) is { } why) throw new InvalidOperationException(why);
        return Define(Find(key)!);
    }

    /// <summary>A style's arsenal, written the first time it is asked for, for a caller that has judged the villager's own
    /// graph (<see cref="WhyNot"/>).</summary>
    [TickThreadOnly]
    internal static Guid Define(Style s)
    {
        lock (Gate)
        {
            if (Written.TryGetValue(s.Key, out var id)) return id;
            id = Write(s.Arsenal, Spec(s), SourceOf(s));
            Written[s.Key] = id;
            return id;
        }
    }

    /// <summary>Tests: forget what was written.</summary>
    internal static void Reset()
    {
        lock (Gate) Written.Clear();
    }
}

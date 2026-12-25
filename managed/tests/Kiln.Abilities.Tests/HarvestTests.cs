// SPDX-License-Identifier: MIT
// Harvest (since 0.2.0-dev.32.17): which entity a harvesting hit lands on (a resource node itself, or a planted crop's
// current growth stage), the refusals (wrong side, the row off, not a player, nothing to hit), the hit sent once with
// the target and the player, and the capability row abilities.harvest, on a fake game (IHarvestWorld).
using Kiln;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class HarvestTests : IDisposable
{
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly IHarvestWorld _world = Harvesting.Backend;
    private readonly FakeWorld _w = new();

    private sealed class TickBackend(bool tick) : IKilnBackend
    {
        public string Version => "0.0.0";
        public bool IsTickThread => tick;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    private sealed class FakeWorld : IHarvestWorld
    {
        public bool Joined;
        public string? Off;
        public string? PlayersMissing;
        public string? HitFails;
        public Exception? Throws;  // a service gone between the row's check and the call
        public readonly HashSet<EntityId> Players = [];
        public readonly Dictionary<EntityId, string> Names = [];
        public readonly HashSet<EntityId> Actors = [];
        public readonly Dictionary<EntityId, HarvestResource?> Nodes = [];  // value null: unreadable
        public readonly Dictionary<EntityId, EntityId> Stages = [];
        public readonly HashSet<EntityId> Offers = [];
        public readonly HashSet<EntityId> Planted = [];  // a planted crop's stage or root, as Crops.IsPlanted answers
        public bool PlantedUnknown;  // queries.crops is off here: Crops cannot tell
        public readonly List<(EntityId Target, EntityId Player)> Hits = [];
        public string? StrikeFails;
        public readonly List<(EntityId Target, EntityId By)> Strikes = [];  // a creature's or nobody's blow
        public readonly HashSet<EntityId> Teachers = [];  // MiningNodeKnowledge
        public readonly HashSet<EntityId> LootBreakers = [];  // RandomLootOnDestroy
        public readonly HashSet<EntityId> Holders = [];  // DefaultInventory
        public readonly Dictionary<EntityId, NodeDrops> Left = [];  // DynamicMiningNode
        public readonly HashSet<EntityId> Felled = [];
        public readonly List<NodeDrops?> LeftAtHit = [];  // what the node had when the blow was sent

        public bool IsJoinedClient => Joined;
        public string? Unavailable() => Off;

        public bool IsPlayer(EntityId player, out string? cannotTell)
        {
            cannotTell = PlayersMissing;
            return cannotTell is null && Players.Contains(player);
        }

        public HarvestEntity? Describe(EntityId e) => Throws is { } x ? throw x : Names.TryGetValue(e, out var n)
            ? new HarvestEntity(new Guid((int)e.Value, 0, 0, new byte[8]), n, DisplayNames.FromDebugName(n), DisplayNameSource.Derived)
            : null;

        public bool IsActor(EntityId e) => Actors.Contains(e);

        public bool? Node(EntityId e, out HarvestResource resource)
        {
            resource = HarvestResource.Other;
            if (!Nodes.TryGetValue(e, out var r)) return false;
            if (r is null) return null;
            resource = r.Value;
            return true;
        }

        public EntityId? Stage(EntityId e) => Stages.TryGetValue(e, out var s) ? s : null;
        public bool? IsPlanted(EntityId e) => PlantedUnknown ? null : Planted.Contains(e);
        public bool HasOffer(EntityId e) => Offers.Contains(e);

        public bool Teaches(EntityId e) => Teachers.Contains(e);
        public bool LootsOnDestroy(EntityId e) => LootBreakers.Contains(e);
        public bool HoldsInventory(EntityId e) => Holders.Contains(e);
        public NodeDrops? ReadDrops(EntityId node) => Left.TryGetValue(node, out var d) ? d : null;

        public bool WriteDrops(EntityId node, NodeDrops drops)
        {
            if (!Left.ContainsKey(node)) return false;
            Left[node] = drops;
            return true;
        }

        public bool? Standing(EntityId node) => Names.ContainsKey(node) ? !Felled.Contains(node) : null;

        public string? Strike(EntityId target, EntityId by)
        {
            if (StrikeFails is not null) return StrikeFails;
            Strikes.Add((target, by));
            LeftAtHit.Add(ReadDrops(target));
            return null;
        }

        public string? Hit(EntityId target, EntityId player, out EntityId impact)
        {
            impact = EntityId.None;
            if (HitFails is not null) return HitFails;
            LeftAtHit.Add(ReadDrops(target));
            Hits.Add((target, player));
            impact = new EntityId(900u + (uint)Hits.Count);
            return null;
        }
    }

    private static readonly EntityId Player = new(7), Aloe = new(10), AloeStage = new(11), Tree = new(20), Rock = new(21),
        Wolf = new(30), Crate = new(40), Gone = new(99);

    public HarvestTests()
    {
        Backend.Current = new TickBackend(true);
        Harvesting.Backend = _w;
        HarvestWithheld.Clear();
        _w.Players.Add(Player);
        _w.Names[Player] = "Player";
        _w.Names[Aloe] = "T4_Plant_Growth_Aloe";
        _w.Names[AloeStage] = "Scatter_Loot_Steppes_Above_Aloe_01_c_harvest";
        _w.Stages[Aloe] = AloeStage;
        _w.Nodes[AloeStage] = HarvestResource.Wood;
        _w.Planted.Add(Aloe);
        _w.Planted.Add(AloeStage);
        _w.Names[Tree] = "Tree_Birch_01";
        _w.Nodes[Tree] = HarvestResource.Wood;
        _w.Names[Rock] = "Rock_Copper_01";
        _w.Nodes[Rock] = HarvestResource.Stone;
        _w.Names[Wolf] = "Fogger_Wolf";
        _w.Actors.Add(Wolf);
        _w.Nodes[Wolf] = HarvestResource.Wood;  // some enemies carry MiningNode too: still a creature
        _w.Names[Crate] = "Crate_01";
    }

    public void Dispose()
    {
        HarvestWithheld.Clear();
        Harvesting.Backend = _world;
        Backend.Current = _backend;
    }

    // ---- the target ----

    [Fact]
    public void A_wild_node_is_its_own_target()
    {
        var r = Harvesting.TargetOf(Rock);
        Assert.Equal(HarvestStatus.Ok, r.Status);
        Assert.True(r.Ok);
        Assert.Null(r.Reason);
        Assert.Equal((Rock, Rock, false, HarvestResource.Stone), (r.Entity, r.Target, r.Planted, r.Resource));
        Assert.Equal("Rock_Copper_01", r.TemplateName);
        Assert.NotNull(r.Template);
        Assert.False(string.IsNullOrEmpty(r.DisplayName));
        Assert.True(r.Impact.IsNone);
        Assert.Empty(_w.Hits);
    }

    [Fact]
    public void A_planted_crop_is_hit_at_its_current_growth_stage()
    {
        var r = Harvesting.TargetOf(Aloe);
        Assert.Equal(HarvestStatus.Ok, r.Status);
        Assert.Equal((Aloe, AloeStage, true, HarvestResource.Wood), (r.Entity, r.Target, r.Planted, r.Resource));
        Assert.Equal("Scatter_Loot_Steppes_Above_Aloe_01_c_harvest", r.TemplateName);
        Assert.Contains("the stage of", r.ToString());
    }

    [Fact]
    public void A_planted_crops_stage_given_as_the_stage_itself_is_planted_too()
    {
        // the stage, not the root: its hit lands on it, and Planted comes from the crop answer (Crops.IsPlanted), not a guess
        var r = Harvesting.TargetOf(AloeStage);
        Assert.Equal(HarvestStatus.Ok, r.Status);
        Assert.Equal((AloeStage, AloeStage, true, HarvestResource.Wood), (r.Entity, r.Target, r.Planted, r.Resource));
        // a wild node of the same kind is not planted
        Assert.False(Harvesting.TargetOf(Rock).Planted);
        // when the crop answer cannot be told (queries.crops off), the stage reads as before: not planted
        _w.PlantedUnknown = true;
        var unknown = Harvesting.TargetOf(AloeStage);
        Assert.Equal((HarvestStatus.Ok, AloeStage, false), (unknown.Status, unknown.Target, unknown.Planted));
        // the root still resolves to its stage, and that is a planted crop's stage whatever the crop answer says
        Assert.True(Harvesting.TargetOf(Aloe).Planted);
    }

    [Fact]
    public void A_creature_is_never_harvested_even_with_a_node()
    {
        var r = Harvesting.TargetOf(Wolf);
        Assert.Equal(HarvestStatus.NotHarvestable, r.Status);
        Assert.Equal(HarvestTargets.ActorText, r.Reason);
        Assert.True(r.Target.IsNone);
        Assert.Equal(DisplayNames.FromDebugName("Fogger_Wolf"), r.DisplayName);
        _w.Stages[Crate] = Wolf;
        Assert.Equal(HarvestTargets.ActorText, Harvesting.TargetOf(Crate).Reason);
    }

    [Fact]
    public void Something_with_no_node_and_no_stage_is_not_harvestable()
    {
        var r = Harvesting.TargetOf(Crate);
        Assert.Equal((HarvestStatus.NotHarvestable, HarvestTargets.NotANodeText), (r.Status, r.Reason));
        _w.Offers.Add(Crate);
        Assert.Equal(HarvestTargets.ByHandText, Harvesting.TargetOf(Crate).Reason);
    }

    [Fact]
    public void A_crop_whose_stage_is_not_a_node_yet_says_why()
    {
        _w.Nodes.Remove(AloeStage);
        var r = Harvesting.TargetOf(Aloe);
        Assert.Equal((HarvestStatus.NotHarvestable, HarvestTargets.GrowingText), (r.Status, r.Reason));
        _w.Offers.Add(AloeStage);  // a seedling stage gathered with E
        Assert.Equal(HarvestTargets.ByHandText, Harvesting.TargetOf(Aloe).Reason);
        _w.Stages[Aloe] = EntityId.None;
        Assert.Equal(HarvestStatus.NotHarvestable, Harvesting.TargetOf(Aloe).Status);
    }

    [Fact]
    public void A_node_whose_inventory_is_not_filled_yet_is_hit_harvested_a_step_later()
    {
        // the game's node program leaves such a node alone in the step it appears: nothing falls, whoever hits it
        _w.Holders.Add(Tree);
        foreach (var r in new[] { Harvesting.TargetOf(Tree), Harvesting.Hit(Tree, Player), Harvesting.HitWith(Tree, new HarvestHit()) })
            Assert.Equal((HarvestStatus.NotHarvestable, HarvestTargets.OwnInventoryText), (r.Status, r.Reason));
        _w.Offers.Add(Tree);  // hazelnuts, coffee: also gathered with E, but that is not why a hit pays nothing now
        Assert.Equal((HarvestStatus.NotHarvestable, HarvestTargets.OwnInventoryText),
            (Harvesting.Hit(Tree, Player).Status, Harvesting.Hit(Tree, Player).Reason));
        Assert.Empty(_w.Hits);
        Assert.Empty(_w.Strikes);
        _w.Holders.Remove(Tree);  // a step later the game has taken DefaultInventory off it
        Assert.Equal(HarvestStatus.Ok, Harvesting.TargetOf(Tree).Status);
    }

    [Fact]
    public void A_crops_stage_whose_inventory_is_not_filled_yet_is_not_hit_harvested()
    {
        _w.Holders.Add(AloeStage);
        Assert.Equal((HarvestStatus.NotHarvestable, HarvestTargets.OwnInventoryText),
            (Harvesting.TargetOf(Aloe).Status, Harvesting.TargetOf(Aloe).Reason));
        _w.Offers.Add(AloeStage);
        var r = Harvesting.Hit(Aloe, Player);
        Assert.Equal((HarvestStatus.NotHarvestable, HarvestTargets.OwnInventoryText), (r.Status, r.Reason));
        Assert.Empty(_w.Hits);
    }

    [Fact]
    public void Missing_entities_and_stages_are_not_loaded()
    {
        Assert.Equal(HarvestStatus.NotLoaded, Harvesting.TargetOf(Gone).Status);
        Assert.Equal(HarvestStatus.NotLoaded, Harvesting.TargetOf(EntityId.None).Status);
        _w.Names.Remove(AloeStage);
        var r = Harvesting.TargetOf(Aloe);
        Assert.Equal(HarvestStatus.NotLoaded, r.Status);
        Assert.Contains("growth stage", r.Reason);
    }

    [Fact]
    public void Node_data_that_cannot_be_read_is_unavailable_not_a_guess()
    {
        _w.Nodes[Rock] = null;
        Assert.Equal((HarvestStatus.Unavailable, HarvestTargets.UnreadableText), (Harvesting.TargetOf(Rock).Status, Harvesting.TargetOf(Rock).Reason));
        _w.Nodes[AloeStage] = null;
        Assert.Equal(HarvestStatus.Unavailable, Harvesting.TargetOf(Aloe).Status);
    }

    [Theory]
    [InlineData("b_harvest_small")]
    [InlineData("c_harvest")]
    [InlineData("d_driedUp")]
    public void Every_node_growth_stage_is_resolved_again_on_each_hit(string stage)
    {
        _w.Names[AloeStage] = "Scatter_Loot_Steppes_Above_Aloe_01_" + stage;
        Assert.Equal(HarvestStatus.Ok, Harvesting.Hit(Aloe, Player).Status);
        Assert.Equal((AloeStage, Player), Assert.Single(_w.Hits));
        _w.Nodes.Remove(AloeStage);  // that same id is now a seedling, not the previous node
        Assert.Equal(HarvestStatus.NotHarvestable, Harvesting.Hit(Aloe, Player).Status);
        Assert.Single(_w.Hits);
    }

    [Fact]
    public void An_entity_id_reused_for_a_character_or_a_building_keeps_no_old_node_answer()
    {
        Assert.True(Harvesting.TargetOf(Tree).Ok);
        _w.Names.Remove(Tree);
        Assert.Equal(HarvestStatus.NotLoaded, Harvesting.Hit(Tree, Player).Status);
        _w.Names[Tree] = "Player";
        _w.Actors.Add(Tree);  // even if a node component also remains
        Assert.Equal(HarvestStatus.NotHarvestable, Harvesting.Hit(Tree, Player).Status);
        _w.Actors.Remove(Tree); _w.Nodes.Remove(Tree); _w.Names[Tree] = "Player_Building";
        Assert.Equal(HarvestStatus.NotHarvestable, Harvesting.Hit(Tree, Player).Status);
        Assert.Empty(_w.Hits);
    }

    [Fact]
    public void Stale_crop_stages_and_actor_stages_never_send_a_hit()
    {
        _w.Stages[Aloe] = Gone;
        Assert.Equal(HarvestStatus.NotLoaded, Harvesting.Hit(Aloe, Player).Status);
        _w.Stages[Aloe] = Wolf;
        Assert.Equal(HarvestStatus.NotHarvestable, Harvesting.Hit(Aloe, Player).Status);
        _w.Stages[Aloe] = Crate;
        Assert.Equal(HarvestStatus.NotHarvestable, Harvesting.Hit(Aloe, Player).Status);
        Assert.Empty(_w.Hits);
    }

    [Fact]
    public void Refusals_always_have_a_display_name_and_off_thread_still_throws_when_unavailable()
    {
        foreach (var e in new[] { EntityId.None, Gone, Crate, Wolf })
            Assert.False(string.IsNullOrWhiteSpace(Harvesting.TargetOf(e).DisplayName));
        _w.Off = "pending";
        Assert.False(string.IsNullOrWhiteSpace(Harvesting.Hit(Tree, Player).DisplayName));
        Backend.Current = new TickBackend(false);
        Assert.Throws<InvalidOperationException>(() => Harvesting.Hit(Tree, Player));
        Assert.Throws<InvalidOperationException>(() => Harvesting.TargetOf(Tree));
        _w.Joined = true;
        Assert.Throws<InvalidOperationException>(() => Harvesting.TargetOf(Tree));
    }

    // ---- the hit ----

    [Fact]
    public void Hit_sends_one_hit_at_the_target_credited_to_the_player()
    {
        var r = Harvesting.Hit(Aloe, Player);
        Assert.Equal(HarvestStatus.Ok, r.Status);
        Assert.Equal(new[] { (AloeStage, Player) }, _w.Hits);
        Assert.Equal(new EntityId(901), r.Impact);
        Assert.Equal((AloeStage, true), (r.Target, r.Planted));
        Assert.StartsWith("harvest hit on", r.ToString());
        Assert.Equal(HarvestStatus.Ok, Harvesting.Hit(Tree, Player).Status);
        Assert.Equal((Tree, Player), _w.Hits[1]);
    }

    [Fact]
    public void A_joined_game_is_the_wrong_side_and_hits_nothing()
    {
        _w.Joined = true;
        var r = Harvesting.Hit(Rock, Player);
        Assert.Equal((HarvestStatus.WrongSide, HarvestCaps.JoinedText), (r.Status, r.Reason));
        Assert.Equal(HarvestStatus.WrongSide, Harvesting.TargetOf(Rock).Status);
        Assert.Empty(_w.Hits);
    }

    [Fact]
    public void The_row_off_is_unavailable_with_its_reason_and_never_throws()
    {
        _w.Off = "needs abilities.programs: symbol abilities/GetProgram: 0 matches";
        var r = Harvesting.Hit(Rock, Player);
        Assert.Equal((HarvestStatus.Unavailable, _w.Off), (r.Status, r.Reason));
        Assert.Equal(HarvestStatus.Unavailable, Harvesting.TargetOf(Rock).Status);
        Assert.Empty(_w.Hits);
    }

    [Fact]
    public void The_player_must_be_a_player_in_the_game()
    {
        var r = Harvesting.Hit(Rock, Crate);
        Assert.Equal(HarvestStatus.NotAPlayer, r.Status);
        Assert.Equal(HarvestStatus.NotAPlayer, Harvesting.Hit(Rock, EntityId.None).Status);
        _w.PlayersMissing = "kiln.players is not loaded";
        Assert.Equal((HarvestStatus.Unavailable, "kiln.players is not loaded"), (Harvesting.Hit(Rock, Player).Status, Harvesting.Hit(Rock, Player).Reason));
        Assert.Empty(_w.Hits);
    }

    [Fact]
    public void Nothing_to_harvest_is_not_hit()
    {
        Assert.Equal(HarvestStatus.NotHarvestable, Harvesting.Hit(Crate, Player).Status);
        Assert.Equal(HarvestStatus.NotHarvestable, Harvesting.Hit(Wolf, Player).Status);
        Assert.Equal(HarvestStatus.NotLoaded, Harvesting.Hit(Gone, Player).Status);
        Assert.Empty(_w.Hits);
    }

    [Fact]
    public void A_hit_the_game_side_refused_is_unavailable_and_keeps_the_target()
    {
        _w.HitFails = "Harvesting.Hit: the game's ImpactRegistry is not loaded yet";
        var r = Harvesting.Hit(Aloe, Player);
        Assert.Equal((HarvestStatus.Unavailable, _w.HitFails), (r.Status, r.Reason));
        Assert.Equal((AloeStage, true, HarvestResource.Wood), (r.Target, r.Planted, r.Resource));
        Assert.True(r.Impact.IsNone);
        Assert.StartsWith("no harvest of", r.ToString());
    }

    [Fact]
    public void A_service_that_fails_under_the_call_is_unavailable_not_a_throw()
    {
        _w.Throws = new KilnUnavailableException("kiln.spawn", "gone");
        var r = Harvesting.Hit(Rock, Player);
        Assert.Equal(HarvestStatus.Unavailable, r.Status);
        Assert.Contains("kiln.spawn", r.Reason);
        Assert.Equal(HarvestStatus.Unavailable, Harvesting.TargetOf(Rock).Status);
        _w.Throws = new InvalidOperationException("Spawn.Inspect: the world is gone");
        Assert.Equal(HarvestStatus.Unavailable, Harvesting.Hit(Rock, Player).Status);
        Assert.Empty(_w.Hits);
    }

    [Fact]
    public void Off_the_tick_thread_it_throws()
    {
        Backend.Current = new TickBackend(false);
        Assert.Throws<InvalidOperationException>(() => Harvesting.Hit(Rock, Player));
        Assert.Throws<InvalidOperationException>(() => Harvesting.TargetOf(Rock));
        Assert.Empty(_w.Hits);
    }

    // ---- HitWith: a creature or nobody, and without drops ----

    private static readonly EntityId Dragon = new(5000), Stranger = new(3), LongGone = new(6000);

    private void WithDragon()
    {
        _w.Names[Dragon] = "Creature_Dragon";
        _w.Actors.Add(Dragon);
    }

    private static NodeDrops Set(int left) => new(true, (byte)left);

    private void StepTo(ulong after) => HarvestWithheld.Step(_w, AbilitiesDispatch.Step + after);

    [Fact]
    public void HitWith_a_player_is_the_same_hit_as_Hit()
    {
        var r = Harvesting.HitWith(Aloe, new HarvestHit { By = Player });
        Assert.Equal((HarvestStatus.Ok, Player, HarvestDrops.Normal), (r.Status, r.By, r.Drops));
        Assert.Equal((AloeStage, new EntityId(901), true), (r.Target, r.Impact, r.Planted));
        var released = Harvesting.Hit(Aloe, Player);
        Assert.Equal((Player, HarvestDrops.Normal), (released.By, released.Drops));
        Assert.Equal(new[] { (AloeStage, Player), (AloeStage, Player) }, _w.Hits);
        Assert.Empty(_w.Strikes);
    }

    [Fact]
    public void A_creature_fells_a_tree_with_a_blow_of_its_own()
    {
        WithDragon();
        var r = Harvesting.HitWith(Tree, new HarvestHit { By = Dragon });
        Assert.Equal((HarvestStatus.Ok, Dragon, HarvestDrops.Normal, Tree), (r.Status, r.By, r.Drops, r.Target));
        Assert.True(r.Impact.IsNone);
        Assert.StartsWith("harvest hit on", r.ToString());
        Assert.Equal((Tree, Dragon), Assert.Single(_w.Strikes));
        Assert.Empty(_w.Hits);
    }

    [Fact]
    public void Nobody_is_the_default_and_hits_nothing_for_a_player()
    {
        var r = Harvesting.HitWith(Rock, new HarvestHit());
        Assert.Equal((HarvestStatus.Ok, EntityId.None, HarvestDrops.Normal), (r.Status, r.By, r.Drops));
        Assert.Equal((Rock, EntityId.None), Assert.Single(_w.Strikes));
        Assert.Empty(_w.Hits);
    }

    [Fact]
    public void Who_struck_must_be_a_player_or_something_in_the_server_world()
    {
        WithDragon();
        var left = Harvesting.HitWith(Tree, new HarvestHit { By = Stranger });  // a player's id with no player
        Assert.Equal((HarvestStatus.NotAPlayer, Stranger), (left.Status, left.By));
        var gone = Harvesting.HitWith(Tree, new HarvestHit { By = LongGone });
        Assert.Equal((HarvestStatus.NotLoaded, LongGone), (gone.Status, gone.By));
        Assert.Contains("struck", gone.Reason);
        // the released call still credits a player and nothing else
        Assert.Equal(HarvestStatus.NotAPlayer, Harvesting.Hit(Tree, Dragon).Status);
        Assert.Equal(HarvestStatus.NotAPlayer, Harvesting.Hit(Tree, EntityId.None).Status);
        _w.PlayersMissing = "kiln.players is not loaded";
        Assert.Equal(HarvestStatus.Unavailable, Harvesting.HitWith(Tree, new HarvestHit { By = Dragon }).Status);
        Assert.Empty(_w.Strikes);
        Assert.Empty(_w.Hits);
    }

    [Fact]
    public void Without_drops_the_node_has_none_left_when_the_blow_is_sent()
    {
        WithDragon();
        _w.Left[Tree] = Set(4);
        var r = Harvesting.HitWith(Tree, new HarvestHit { By = Dragon, Drops = HarvestDrops.None });
        Assert.Equal((HarvestStatus.Ok, HarvestDrops.None), (r.Status, r.Drops));
        Assert.Contains("no drops", r.ToString());
        Assert.Equal(new NodeDrops?[] { Set(0) }, _w.LeftAtHit);
        _w.Felled.Add(Tree);
        StepTo(HarvestWithheld.Steps + 1);
        Assert.Equal(Set(0), _w.Left[Tree]);  // a felled node never gets its drops back: a later hit would pay them
    }

    [Fact]
    public void Without_drops_by_a_player_is_the_players_hit()
    {
        _w.Left[Tree] = Set(4);
        var r = Harvesting.HitWith(Tree, new HarvestHit { By = Player, Drops = HarvestDrops.None });
        Assert.Equal((HarvestStatus.Ok, Player, HarvestDrops.None), (r.Status, r.By, r.Drops));
        Assert.Equal((Tree, Player), Assert.Single(_w.Hits));
        Assert.Equal(new NodeDrops?[] { Set(0) }, _w.LeftAtHit);
        Assert.Empty(_w.Strikes);
    }

    [Fact]
    public void A_normal_hit_leaves_the_drops_alone()
    {
        _w.Left[Tree] = Set(4);
        Harvesting.HitWith(Tree, new HarvestHit());
        Harvesting.Hit(Tree, Player);
        Assert.Equal(new NodeDrops?[] { Set(4), Set(4) }, _w.LeftAtHit);
    }

    [Fact]
    public void A_node_that_still_stands_after_the_blow_gets_its_drops_back()
    {
        _w.Left[Tree] = Set(3);  // hit before: one drop given
        Harvesting.HitWith(Tree, new HarvestHit { Drops = HarvestDrops.None });
        StepTo(HarvestWithheld.Steps - 1);
        Assert.Equal(Set(0), _w.Left[Tree]);
        StepTo(HarvestWithheld.Steps);
        Assert.Equal(Set(3), _w.Left[Tree]);
        _w.Left[Tree] = Set(0);  // the game's own change afterwards is not undone
        StepTo(HarvestWithheld.Steps * 3);
        Assert.Equal(Set(0), _w.Left[Tree]);
    }

    [Fact]
    public void A_second_blow_before_that_keeps_the_first_count()
    {
        _w.Left[Tree] = Set(3);
        Harvesting.HitWith(Tree, new HarvestHit { Drops = HarvestDrops.None });
        Harvesting.HitWith(Tree, new HarvestHit { Drops = HarvestDrops.None });
        Assert.Equal(new NodeDrops?[] { Set(0), Set(0) }, _w.LeftAtHit);
        StepTo(HarvestWithheld.Steps);
        Assert.Equal(Set(3), _w.Left[Tree]);
    }

    [Fact]
    public void A_count_the_game_wrote_meanwhile_is_left_as_it_is()
    {
        _w.Left[Tree] = Set(3);
        Harvesting.HitWith(Tree, new HarvestHit { Drops = HarvestDrops.None });
        _w.Left[Tree] = Set(2);  // the game set it (a new node at the same id, or its own program)
        StepTo(HarvestWithheld.Steps);
        Assert.Equal(Set(2), _w.Left[Tree]);
    }

    [Fact]
    public void A_blow_that_was_not_sent_leaves_the_node_as_it_was()
    {
        _w.Left[Tree] = Set(3);
        _w.StrikeFails = "kiln.combat cannot hit on this build";
        var r = Harvesting.HitWith(Tree, new HarvestHit { Drops = HarvestDrops.None });
        Assert.Equal((HarvestStatus.Unavailable, _w.StrikeFails, HarvestDrops.None), (r.Status, r.Reason, r.Drops));
        Assert.Equal(Set(3), _w.Left[Tree]);
        _w.HitFails = "no registry";
        Assert.Equal(HarvestStatus.Unavailable, Harvesting.HitWith(Tree, new HarvestHit { By = Player, Drops = HarvestDrops.None }).Status);
        Assert.Equal(Set(3), _w.Left[Tree]);
    }

    [Fact]
    public void A_failed_blow_does_not_give_back_what_an_earlier_one_holds()
    {
        _w.Left[Tree] = Set(3);
        Harvesting.HitWith(Tree, new HarvestHit { Drops = HarvestDrops.None });
        _w.StrikeFails = "not now";
        Harvesting.HitWith(Tree, new HarvestHit { Drops = HarvestDrops.None });
        Assert.Equal(Set(0), _w.Left[Tree]);  // the first blow is still on its way
        StepTo(HarvestWithheld.Steps);
        Assert.Equal(Set(3), _w.Left[Tree]);
    }

    [Fact]
    public void Drops_that_cannot_be_withheld_hit_nothing()
    {
        var r = Harvesting.HitWith(Tree, new HarvestHit { Drops = HarvestDrops.None });
        Assert.Equal((HarvestStatus.Unavailable, HarvestWithheld.UnreadableText), (r.Status, r.Reason));
        Assert.Empty(_w.Strikes);
    }

    [Fact]
    public void Without_drops_a_planted_crop_is_emptied_at_its_stage()
    {
        _w.Left[AloeStage] = Set(1);
        var r = Harvesting.HitWith(Aloe, new HarvestHit { Drops = HarvestDrops.None });
        Assert.Equal((HarvestStatus.Ok, AloeStage), (r.Status, r.Target));
        Assert.Equal((AloeStage, EntityId.None), Assert.Single(_w.Strikes));
        Assert.Equal(Set(0), _w.Left[AloeStage]);
    }

    [Fact]
    public void A_skill_point_plant_is_only_a_players()
    {
        WithDragon();
        _w.Teachers.Add(Tree);
        foreach (var by in new[] { EntityId.None, Dragon })
        {
            var no = Harvesting.HitWith(Tree, new HarvestHit { By = by });
            Assert.Equal((HarvestStatus.NotHarvestable, HarvestTargets.TeachesText, by), (no.Status, no.Reason, no.By));
        }
        Assert.Empty(_w.Strikes);
        Assert.Equal(HarvestStatus.Ok, Harvesting.HitWith(Tree, new HarvestHit { By = Player }).Status);
        Assert.Equal(HarvestStatus.Ok, Harvesting.TargetOf(Tree).Status);
    }

    [Fact]
    public void A_node_that_breaks_into_random_loot_cannot_be_felled_without_it()
    {
        _w.Left[Rock] = Set(3);
        _w.LootBreakers.Add(Rock);
        var no = Harvesting.HitWith(Rock, new HarvestHit { Drops = HarvestDrops.None });
        Assert.Equal((HarvestStatus.NotHarvestable, HarvestTargets.BreaksIntoLootText), (no.Status, no.Reason));
        Assert.Equal(Set(3), _w.Left[Rock]);
        Assert.Empty(_w.Strikes);
        Assert.Equal(HarvestStatus.Ok, Harvesting.HitWith(Rock, new HarvestHit()).Status);
    }

    [Fact]
    public void HitWith_refuses_like_Hit_and_reads_back_what_was_asked()
    {
        var hit = new HarvestHit { Drops = HarvestDrops.None };
        var no = Harvesting.HitWith(Crate, hit);
        Assert.Equal((HarvestStatus.NotHarvestable, HarvestDrops.None), (no.Status, no.Drops));
        Assert.Equal(HarvestStatus.NotHarvestable, Harvesting.HitWith(Wolf, hit).Status);
        Assert.Equal(HarvestStatus.NotLoaded, Harvesting.HitWith(Gone, hit).Status);
        _w.Joined = true;
        var joined = Harvesting.HitWith(Tree, hit);
        Assert.Equal((HarvestStatus.WrongSide, HarvestDrops.None), (joined.Status, joined.Drops));
        _w.Joined = false;
        _w.Off = "pending";
        Assert.Equal(HarvestStatus.Unavailable, Harvesting.HitWith(Tree, hit).Status);
        _w.Off = null;
        _w.Throws = new KilnUnavailableException("kiln.spawn", "gone");
        Assert.Equal(HarvestStatus.Unavailable, Harvesting.HitWith(Tree, hit).Status);
        Assert.Empty(_w.Strikes);
        Assert.Empty(_w.Hits);
    }

    [Fact]
    public void A_wrong_call_throws_rather_than_reads_as_unavailable()
    {
        Assert.Throws<ArgumentNullException>(() => Harvesting.HitWith(Tree, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => Harvesting.HitWith(Tree, new HarvestHit { Drops = (HarvestDrops)7 }));
        Backend.Current = new TickBackend(false);
        Assert.Throws<InvalidOperationException>(() => Harvesting.HitWith(Tree, new HarvestHit()));
        Assert.Empty(_w.Strikes);
    }

    // ---- the game's data ----

    [Fact]
    public void The_resource_kind_is_the_game_enums_own_name()
    {
        (string, long)[] values = [("Wood", 0), ("Stone", 1)];
        Assert.Equal(HarvestResource.Wood, HarvestCaps.ResourceNamed(values, 0));
        Assert.Equal(HarvestResource.Stone, HarvestCaps.ResourceNamed(values, 1));
        Assert.Equal(HarvestResource.Other, HarvestCaps.ResourceNamed(values, 2));               // a value the enum lacks
        Assert.Equal(HarvestResource.Other, HarvestCaps.ResourceNamed([("Crystal", 2)], 2));     // a kind a game update added
        Assert.Equal(HarvestResource.Other, HarvestCaps.ResourceNamed([("Other", 0)], 0));
        Assert.Equal(HarvestResource.Stone, HarvestCaps.ResourceNamed([("Stone", 0), ("Wood", 1)], 0));  // renumbered
    }

    [Fact]
    public void Kiln_Abilities_embeds_the_harvest_program()
    {
        var blob = HarvestCaps.Blob;
        Assert.True(blob.Length > 64);
        Assert.True(blob.AsSpan().IndexOf(Harvesting.Program.ToByteArray()) >= 0, "the blob carries Harvesting.Program's GUID");
        Assert.Equal("abilities.harvest", Harvesting.Capability);
    }

    // ---- the row ----

    private static readonly (CapabilityState, CapabilityReason, string) BuffsOn = (CapabilityState.Available, CapabilityReason.None, "");

    private static (CapabilityState State, CapabilityReason Reason, string Text) Decide(bool joined = false,
        (CapabilityState, CapabilityReason, string)? buffs = null, bool players = true, bool world = true, bool templateReads = true,
        bool types = true, bool resources = true, bool? skill = true, string? refused = null) =>
        HarvestCaps.Decide(joined, buffs ?? BuffsOn, players, world, templateReads, types, resources, skill, refused);

    [Fact]
    public void The_row_is_on_with_everything_here()
    {
        Assert.Equal((CapabilityState.Available, CapabilityReason.None, ""), Decide());
    }

    [Fact]
    public void The_row_says_each_missing_part()
    {
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.WrongSide, HarvestCaps.JoinedText), Decide(joined: true));
        var off = (CapabilityState.Unavailable, CapabilityReason.SymbolMissing, "needs abilities.programs: symbol abilities/GetProgram: 0 matches");
        Assert.Equal(off, Decide(buffs: off));
        Assert.Equal(CapabilityReason.ServiceMissing, Decide(players: false).Reason);
        Assert.Contains("kiln.players", Decide(players: false).Text);
        Assert.Equal(CapabilityReason.ServiceMissing, Decide(world: false).Reason);
        Assert.Equal(CapabilityReason.ServiceOlder, Decide(templateReads: false).Reason);
        Assert.Equal(CapabilityReason.SymbolMissing, Decide(types: false).Reason);
        Assert.Contains("MiningNode", Decide(types: false).Text);
        Assert.Equal(CapabilityReason.ServiceMissing, Decide(resources: false).Reason);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.SymbolMissing, HarvestCaps.NoSkillText), Decide(skill: false));
        var refused = Decide(refused: "bad blob");
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.Faulted), (refused.State, refused.Reason));
        Assert.Contains("bad blob", refused.Text);
        // every state is Unavailable or Pending, never a throw: an unresolved build is held, not crashed
        Assert.Equal(CapabilityState.Unavailable, Decide(joined: true, buffs: off, players: false).State);
    }

    [Fact]
    public void The_row_waits_for_a_server_world()
    {
        var waiting = (CapabilityState.Pending, CapabilityReason.Session, AbilitiesCaps.WaitingText);
        Assert.Equal(waiting, Decide(buffs: waiting, skill: null));
        Assert.Equal(waiting, Decide(skill: null));
        // a wait does not hide a part that is missing for good
        Assert.Equal(CapabilityState.Unavailable, Decide(buffs: waiting, templateReads: false).State);
        Assert.Equal(CapabilityReason.WrongSide, Decide(joined: true, buffs: waiting).Reason);
    }
}

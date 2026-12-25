// SPDX-License-Identifier: MIT
// Harvest (since 0.2.0-dev.32.17): one harvesting hit on one plant, bush, tree, rock or ore vein, credited to a player,
// so the game makes its own drops. The hit is Kiln's program Harvest/programs/harvest_hit.kimp (the game's ApplyDamage
// from the player, run with Abilities.RunProgram at the target): the game's mining_node_events turns its HitEvent into
// the node's drops (the yield, the player's skills, into the backpack or onto the ground), as for a player's swing.
// Since 0.2.0-dev.33.31 (HitWith) also struck by a creature or nobody: a raw kiln.combat hit, not ApplyDamage (so no
// permission check), its root Combat.NoPlayer, an id no player can have; and without drops (HarvestWithheld.cs).
// Kiln finds the target itself from the game's data: the entity is a resource node (its template has the game's
// MiningNode), or a growing plant whose current stage is one (DynamicUpgrade.entityId). Evidence: docs/re/combat.md
// "Resource nodes and harvest hits"; guide: docs/kiln/services/abilities.md "Harvesting".
namespace Kiln;

/// <summary>How a <see cref="Harvesting.Hit"/> or a <see cref="Harvesting.TargetOf"/> went. Since 0.2.0-dev.32.17.</summary>
public enum HarvestStatus
{
    /// <summary>The hit was sent to the game (<see cref="Harvesting.Hit"/>), or the entity can be harvested now
    /// (<see cref="Harvesting.TargetOf"/>).</summary>
    Ok = 0,
    /// <summary>Nothing to harvest with a hit: not a plant, bush, tree, rock or ore vein (the game's resource nodes), a
    /// creature, a crop still growing, or one that is gathered by hand (with E: <c>Gameplay.Inject.Loot</c>). Also a node with
    /// an inventory of its own, such as a hazelnut bush with fruit, while it has just appeared: the game pays for a hit on it
    /// once it has filled that inventory, normally a step later, so ask again then.</summary>
    NotHarvestable = 1,
    /// <summary>The entity (or its current growth stage) is not in the server world: gone, or never loaded. From
    /// <see cref="Harvesting.HitWith"/> also: the creature said to have struck is not.</summary>
    NotLoaded = 2,
    /// <summary>A game joined to a server: harvesting is the server's (call it from the server's mods).</summary>
    WrongSide = 3,
    /// <summary>Harvesting does not work here now: capability <see cref="Harvesting.Capability"/> is off or pending (no
    /// server world yet, an unknown game build, a part Kiln needs is missing). <see cref="HarvestResult.Reason"/> says
    /// why.</summary>
    Unavailable = 4,
    /// <summary>The player to credit is not a player in the game.</summary>
    NotAPlayer = 5,
}

/// <summary>What a harvesting hit pays (<see cref="HarvestHit.Drops"/>). Since 0.2.0-dev.33.31.</summary>
public enum HarvestDrops
{
    /// <summary>The game's own drops: into the striking player's backpack or onto the ground, as the node says.</summary>
    Normal = 0,
    /// <summary>Nothing: the tree falls (the rock breaks) and gives neither a backpack nor the ground anything.</summary>
    None = 1,
}

/// <summary>Who strikes and what the strike pays, for <see cref="Harvesting.HitWith"/>. The default is a blow of
/// nobody's with the game's own drops. Since 0.2.0-dev.33.31.</summary>
public sealed record HarvestHit
{
    /// <summary>Who strikes: a player (the harvest is theirs, as with <see cref="Harvesting.Hit"/>), a creature (a
    /// mod's own too), or <see cref="EntityId.None"/> (the default) for nobody. A creature's or nobody's blow counts for
    /// no player.</summary>
    public EntityId By { get; init; }

    /// <summary>What the hit pays: the game's own drops (the default), or nothing.</summary>
    public HarvestDrops Drops { get; init; }
}

/// <summary>What a resource node gives when it is hit: the game's kind of gathered resource. Since 0.2.0-dev.32.17.</summary>
public enum HarvestResource
{
    /// <summary>A kind Kiln has no name for (one a game update added), or no node.</summary>
    Other = 0,
    /// <summary>Wood: trees, bushes and plants (the game counts every plant as wood).</summary>
    Wood = 1,
    /// <summary>Stone: rocks, clay and ore veins.</summary>
    Stone = 2,
}

/// <summary>The answer of <see cref="Harvesting.Hit"/>, <see cref="Harvesting.HitWith"/> or
/// <see cref="Harvesting.TargetOf"/>: whether the entity was (or can be) harvested with a hit, which entity the hit lands
/// on, and why not. Since 0.2.0-dev.32.17.</summary>
public sealed record HarvestResult : IKilnResult
{
    internal HarvestResult(HarvestStatus status, EntityId entity, string? reason)
    {
        Status = status;
        Entity = entity;
        Reason = status == HarvestStatus.Ok ? null : reason ?? status.ToString();
    }

    /// <summary>How it went.</summary>
    public HarvestStatus Status { get; }

    /// <summary>True when the hit was sent to the game (<see cref="Harvesting.Hit"/>) or the entity can be harvested now
    /// (<see cref="Harvesting.TargetOf"/>).</summary>
    public bool Ok => Status == HarvestStatus.Ok;

    /// <summary>Why not; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }

    /// <summary>The entity you asked about.</summary>
    public EntityId Entity { get; }

    /// <summary>The entity the hit lands on: <see cref="Entity"/> itself for a plant, bush, tree, rock or ore vein, or a
    /// planted crop's current growth stage. None when there is none.</summary>
    public EntityId Target { get; init; }

    /// <summary>The target is a planted crop's growth stage: <see cref="Entity"/> is the planted crop (its growth root), or the
    /// stage itself. False for a wild plant, and also when Kiln cannot tell (<c>queries.crops</c> is off: see
    /// <see cref="Crops.IsPlanted"/>).</summary>
    public bool Planted { get; init; }

    /// <summary>What the target gives when hit (the game's kind); <see cref="HarvestResource.Other"/> when there is no
    /// target.</summary>
    public HarvestResource Resource { get; init; }

    /// <summary>The target's template, when there is a target.</summary>
    public Guid? Template { get; init; }

    /// <summary>The target's template name (the game's debug name), when there is a target.</summary>
    public string? TemplateName { get; init; }

    /// <summary>The name players see for the target (or for <see cref="Entity"/> when there is no target), never null or
    /// empty: the game's name where Kiln has one, else one made from the template name.</summary>
    public string DisplayName { get; init; } = DisplayNames.Unnamed;

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource { get; init; } = DisplayNameSource.Derived;

    /// <summary>The short-lived impact entity that delivers the hit (<see cref="Harvesting.Hit"/>; it removes itself about a
    /// second later). None for <see cref="Harvesting.TargetOf"/> and when nothing was hit.</summary>
    public EntityId Impact { get; init; }

    /// <summary>Who struck, as asked: the player, the creature, or <see cref="EntityId.None"/> for nobody (and from
    /// <see cref="Harvesting.TargetOf"/>). Since 0.2.0-dev.33.31.</summary>
    public EntityId By { get; init; }

    /// <summary>What the hit pays, as asked: <see cref="HarvestDrops.Normal"/> the game's own drops,
    /// <see cref="HarvestDrops.None"/> nothing. Since 0.2.0-dev.33.31.</summary>
    public HarvestDrops Drops { get; init; }

    /// <summary>A blow went to the game (not only <see cref="Harvesting.TargetOf"/>): a creature's and nobody's have no
    /// <see cref="Impact"/> entity to tell it by.</summary>
    internal bool Sent { get; init; }

    /// <summary>"harvest hit on …", or the status and the reason.</summary>
    public override string ToString() => Ok
        ? $"harvest {(Sent ? "hit on" : "target")} {DisplayName} ({Target}{(Planted ? $", the stage of {Entity}" : "")}, {Resource}{(Drops == HarvestDrops.None ? ", no drops" : "")})"
        : $"no harvest of {Entity}: {Status}: {Reason}";
}

/// <summary>
/// One harvesting hit on one plant, bush, tree, rock or ore vein, credited to a player, so the game makes its own
/// drops: the node's yield, the player's skill bonuses, regrowth where the game regrows, and the items go into the
/// player's backpack or onto the ground as the game decides. Kiln adds no loot of its own. Since 0.2.0-dev.32.17.
/// <see cref="HitWith"/> strikes the same way for a creature or nobody, and without drops.
/// </summary>
/// <remarks>
/// <para>Kiln finds what to hit: pass a wild plant, bush, tree, rock or ore vein, or a planted crop (Kiln hits its current
/// growth stage). Your mod never needs the game's entity names. <see cref="TargetOf"/> tells you, without hitting,
/// what a hit would land on and whether it can be harvested now. Which stage counts as ripe is your mod's choice: a
/// crop's early stages may be harvestable too and give less.</para>
/// <para>The hit is the game's own damage from the player (Kiln's small Impact program calls the game's ApplyDamage
/// with a large single-target hit intended to finish a node at once (the game's damage rules still apply); no hit reaction, no
/// push-back, the game's "Skill" weapon category, which Kiln's gem triggers skip).
/// Crops and stages gathered by hand (with E, such as a seedling stage) are not hit-harvested: use
/// <c>Gameplay.Inject.Loot</c> for those (<see cref="HarvestStatus.NotHarvestable"/> says so). Creatures are never hit
/// (<see cref="Combat"/> is for those).</para>
/// <para>Server only (a dedicated server, or a game that hosts its world), tick thread. Capability
/// <see cref="Capability"/>; a call while it is off answers <see cref="HarvestStatus.Unavailable"/> with the reason,
/// rather than throwing for that state. All three methods throw <see cref="InvalidOperationException"/> off the tick
/// thread, including while unavailable or on a joined client. Guide: docs/kiln/services/abilities.md "Harvesting".</para>
/// </remarks>
/// <example>
/// <code>
/// var r = Harvesting.Hit(crop, player);
/// if (!r.Ok) Log.Info($"not harvested: {r.Reason}");
/// </code>
/// </example>
public static class Harvesting
{
    /// <summary>The capability row of <see cref="Hit"/>, <see cref="HitWith"/> and <see cref="TargetOf"/>:
    /// <c>abilities.harvest</c>.</summary>
    public const string Capability = "abilities.harvest";

    /// <summary>Kiln's harvesting program (Harvest/programs/harvest_hit.kimp; fixed forever).</summary>
    internal static readonly Guid Program = new("6b696c6e-6861-7276-8000-000000000001");

    /// <summary>The program's variables RunProgram's configs set.</summary>
    internal const string TargetVariable = "Target::value", CategoryVariable = "WeaponCategory::value";

    // ---- seams (tests) ----
    internal static IHarvestWorld Backend { get; set; } = new KilnHarvestWorld();

    /// <summary>
    /// Gives <paramref name="entity"/> one harvesting hit credited to <paramref name="player"/>: the game makes the drops
    /// a player's hit makes (its yield, the player's skills, into the backpack or onto the ground, a felled tree falls).
    /// <paramref name="entity"/> is a plant, bush, tree, rock or ore vein, or a planted crop (its current growth stage is
    /// hit). Server, tick thread. Since 0.2.0-dev.32.17.
    /// </summary>
    /// <param name="entity">What to harvest.</param>
    /// <param name="player">The player the harvest is credited to (a player in the game).</param>
    /// <returns><see cref="HarvestStatus.Ok"/> once the hit is on its way (the game applies it in its next step);
    /// otherwise why not, and nothing was hit.</returns>
    /// <exception cref="InvalidOperationException">Called off the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public static HarvestResult Hit(EntityId entity, EntityId player)
    {
        Game.AssertTickThread();
        return Send(entity, new HarvestHit { By = player }, playersOnly: true);
    }

    /// <summary>
    /// Gives <paramref name="entity"/> one harvesting hit struck by a player, a creature or nobody, with the game's own
    /// drops or none: a dragon that rams a tree down, a storm that fells one, a felling that leaves no wood behind.
    /// The tree falls and grows back as after a player's hit. Server, tick thread. Since 0.2.0-dev.33.31.
    /// </summary>
    /// <remarks>
    /// <para><b>A player</b> (<see cref="HarvestHit.By"/>): the hit of <see cref="Hit"/>. The harvest is the player's (their
    /// backpack or the ground as the node says, their skills, the game's permission check for them).</para>
    /// <para><b>A creature or nobody</b>: the blow counts for no player: no XP, quests, statistics or skill bonus, and a
    /// node's drops fall onto the ground. The game asks nobody's permission for such a blow, so it also fells a tree
    /// inside a player's base. Where it must not, ask first: <c>Bases.At(position)</c> is the base there (null: none), and
    /// <c>Gameplay.IsDenied(Gameplay.Unowned, position, GameplayActions.Loot, out _)</c> says whether a mod's zone
    /// forbids it. <see cref="EntityHurtEvent"/> sees the blow, with the creature as its attacker (None for nobody), and
    /// can cancel it. A skill-point plant is refused (<see cref="HarvestStatus.NotHarvestable"/>): it
    /// teaches the one who harvests it.</para>
    /// <para><b>Without drops</b> (<see cref="HarvestDrops.None"/>): the node has no drops left when the blow lands, so
    /// nothing goes to a backpack or the ground, whoever strikes. Another hit on the same node in that moment gets nothing
    /// either. A node that still stands (the game refused the blow) has its drops again within about a second. A node that
    /// breaks into random loot of its own (some ancient containers) is refused with <see cref="HarvestDrops.None"/>.</para>
    /// <para><b>Many at once</b>: a hundred trees in one step are fine. The game applies hits on about 250 different things
    /// a step and drops the rest, so spread more than that over several steps; a tree it dropped keeps standing.</para>
    /// <para><b>How it sounds</b>: a tree's own fall and break sounds and effects play. The strike itself makes no sound
    /// and no sparks for a creature's or nobody's blow, so play your own where it should be heard.</para>
    /// <para>The answer says what was sent, not what the game then did with it: <see cref="TargetOf"/> or the node's
    /// health in a later step says that.</para>
    /// </remarks>
    /// <param name="entity">What to strike: a plant, bush, tree, rock or ore vein, or a planted crop.</param>
    /// <param name="hit">Who strikes and what it pays.</param>
    /// <returns><see cref="HarvestStatus.Ok"/> once the hit is on its way, with <see cref="HarvestResult.By"/> and
    /// <see cref="HarvestResult.Drops"/> read back; otherwise why not, and nothing was hit.
    /// <see cref="HarvestResult.Impact"/> is None for a creature's and nobody's blow.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="hit"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="HarvestHit.Drops"/> is no <see cref="HarvestDrops"/> value.</exception>
    /// <exception cref="InvalidOperationException">Called off the tick thread.</exception>
    /// <example>
    /// <code>
    /// var r = Harvesting.HitWith(tree, new HarvestHit { By = dragon, Drops = HarvestDrops.None });
    /// if (!r.Ok) Log.Info($"not felled: {r.Reason}");
    /// </code>
    /// </example>
    [ServerOnly]
    [TickThreadOnly]
    public static HarvestResult HitWith(EntityId entity, HarvestHit hit)
    {
        ArgumentNullException.ThrowIfNull(hit);
        if (hit.Drops is not (HarvestDrops.Normal or HarvestDrops.None))
            throw new ArgumentOutOfRangeException(nameof(hit), hit.Drops, "HarvestHit.Drops is Normal or None");
        Game.AssertTickThread();
        return Send(entity, hit, playersOnly: false);
    }

    // Both hits. playersOnly: the released Hit, whose "nobody" is not a player.
    private static HarvestResult Send(EntityId entity, HarvestHit hit, bool playersOnly)
    {
        HarvestResult No(HarvestStatus status, string? why) => AsAsked(new HarvestResult(status, entity, why), hit);
        try
        {
            if (Refuse(entity) is { } no) return AsAsked(no, hit);
            var player = false;
            if (playersOnly || !hit.By.IsNone)
            {
                player = Backend.IsPlayer(hit.By, out var playerWhy);
                if (playerWhy is not null) return No(HarvestStatus.Unavailable, playerWhy);
                if (!player && (playersOnly || HarvestCaps.IsPlayerId(hit.By)))
                    return No(HarvestStatus.NotAPlayer, $"{hit.By} is not a player in the game");
                if (!player && Backend.Describe(hit.By) is null)
                    return No(HarvestStatus.NotLoaded, $"{hit.By}, said to have struck, is not in the server world");
            }
            var found = HarvestTargets.Resolve(Backend, entity);
            if (!found.Ok) return AsAsked(found, hit);
            HarvestResult Not(HarvestStatus status, string why) => AsAsked(new HarvestResult(status, entity, why) with
            {
                Target = found.Target, Planted = found.Planted, Resource = found.Resource, Template = found.Template,
                TemplateName = found.TemplateName, DisplayName = found.DisplayName, DisplayNameSource = found.DisplayNameSource,
            }, hit);
            if (!player && Backend.Teaches(found.Target)) return Not(HarvestStatus.NotHarvestable, HarvestTargets.TeachesText);
            var withheld = false;
            if (hit.Drops == HarvestDrops.None)
            {
                if (Backend.LootsOnDestroy(found.Target))
                    return Not(HarvestStatus.NotHarvestable, HarvestTargets.BreaksIntoLootText);
                if (HarvestWithheld.Withhold(Backend, found.Target, out withheld) is { } cannot)
                    return Not(HarvestStatus.Unavailable, cannot);
            }
            var impact = EntityId.None;
            var failed = player ? Backend.Hit(found.Target, hit.By, out impact) : Backend.Strike(found.Target, hit.By);
            if (failed is not null)
            {
                if (withheld) HarvestWithheld.Undo(Backend, found.Target);
                return Not(HarvestStatus.Unavailable, failed);
            }
            return AsAsked(found with { Impact = impact, Sent = true }, hit);
        }
        catch (Exception e) when (Gone(e))
        {
            return No(HarvestStatus.Unavailable, e.Message);
        }
    }

    private static HarvestResult AsAsked(HarvestResult result, HarvestHit hit) => result with { By = hit.By, Drops = hit.Drops };

    /// <summary>
    /// What <see cref="Hit"/> would hit for <paramref name="entity"/> now, without hitting: <see cref="HarvestResult.Ok"/>
    /// when it can be harvested, with the <see cref="HarvestResult.Target"/>, whether it is a planted crop's stage and
    /// what it gives; otherwise why not. Server, tick thread. Since 0.2.0-dev.32.17.
    /// </summary>
    /// <param name="entity">A plant, bush, tree, rock or ore vein, or a planted crop.</param>
    /// <exception cref="InvalidOperationException">Called off the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public static HarvestResult TargetOf(EntityId entity)
    {
        Game.AssertTickThread();
        try
        {
            return Refuse(entity) ?? HarvestTargets.Resolve(Backend, entity);
        }
        catch (Exception e) when (Gone(e))
        {
            return new HarvestResult(HarvestStatus.Unavailable, entity, e.Message);
        }
    }

    // A service that went away (or a world that ended) between the row's check and a read: Unavailable, never a throw.
    // The tick-thread check above stays a throw (a caller's mistake, not the game's state).
    private static bool Gone(Exception e) => e is NotSupportedException or InvalidOperationException or ArgumentException;

    // The side and the capability row, before anything is read.
    private static HarvestResult? Refuse(EntityId entity)
    {
        if (Backend.IsJoinedClient)
            return new HarvestResult(HarvestStatus.WrongSide, entity, HarvestCaps.JoinedText);
        if (Backend.Unavailable() is { } why) return new HarvestResult(HarvestStatus.Unavailable, entity, why);
        return null;
    }
}

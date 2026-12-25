// SPDX-License-Identifier: MIT
// The travel rules (PlayerRules.TravelFromShroud, TravelWhileFalling, TravelWhileGliding, TravelUnderWater and
// TravelWaitForGround; since 1.0).
// The server's world reads them from kiln.world.travel (native/services/world/travel.cpp). The player's own game needs them
// too, or its map refuses what the server allows: a hosting game's are set here, another Kiln game gets kiln:rules
// message 5. Nothing is written, sent or read for a player whose rules grant no travel.
namespace Kiln;

internal static unsafe class RulesTravel
{
    internal const ushort MsgTravel = 5;

    /// <summary>Message 5 (since 1.0), server to client: the travel grants of that game's player (KILN_TRAVEL_*; 0: none).
    /// An older game has no handler for it and drops it unread; an older server never sends it.</summary>
    internal readonly record struct TravelMsg(uint Grants);

    internal static void Write(TravelMsg m, NetWriter w) => w.UInt32(m.Grants);

    internal static TravelMsg Read(ref NetReader r)
    {
        var grants = r.UInt32();
        if (!IsPadding(r.Rest())) throw new NetFormatException("trailing travel rules data");
        return new(grants);
    }

    // The game's transport fills a frame up to a multiple of 4 with up to 3 zero bytes (kiln#448). From 33.34 on this is
    // TransportPadding.Is in Kiln.Network.
    private static bool IsPadding(ReadOnlySpan<byte> rest) => rest.Length <= 3 && rest.IndexOfAnyExcept((byte)0) < 0;

    // The grants that change what the game answers: these a player's own game needs too. The wait is the server's alone.
    private const uint CheckGrants = TravelNative.FromShroud | TravelNative.WhileFalling | TravelNative.UnderWater |
                                     TravelNative.WhileGliding;

    internal static uint GrantsOf(EffectiveRules e) =>
        (e.TravelFromShroud ? TravelNative.FromShroud : 0) | (e.TravelWhileFalling ? TravelNative.WhileFalling : 0) |
        (e.TravelUnderWater ? TravelNative.UnderWater : 0) | (e.TravelWhileGliding ? TravelNative.WhileGliding : 0) |
        (e.TravelWaitForGround ? TravelNative.WaitForGround : 0);

    /// <summary>Tests: the parts of kiln.world.travel that work, in place of the native table's answer.</summary>
    internal static uint? PartsOverride;

    private static uint Parts => PartsOverride ?? TravelNative.Parts;

    // A travel rule this build (or an older kiln.world) cannot keep stays off and is listed in Denied.
    internal static EffectiveRules Supported(EffectiveRules rules)
    {
        if (GrantsOf(rules) == 0) return rules;
        var parts = Parts;
        // the cast part tells which teleports are travels: a respawn or a rescue of the game's must not wait
        const uint Wait = TravelNative.WaitPart | TravelNative.CastPart;
        if (rules.TravelWaitForGround && (parts & Wait) != Wait)
            rules = rules with { TravelWaitForGround = false, Denied = [.. rules.Denied, "travelWaitForGroundUnavailable"] };
        if ((GrantsOf(rules) & CheckGrants) == 0) return rules;
        if ((parts & TravelNative.GrantPart) == 0)
            return rules with
            {
                TravelFromShroud = false, TravelWhileFalling = false, TravelWhileGliding = false, TravelUnderWater = false,
                Denied = [.. rules.Denied, "travelUnavailable"],
            };
        if (rules.TravelWhileGliding && (parts & TravelNative.GlidePart) == 0)
            return rules with { TravelWhileGliding = false, Denied = [.. rules.Denied, "travelWhileGlidingUnavailable"] };
        return rules;
    }

    // ---------------------------------------------------------------------------------------- server ------

    /// <summary>Tests: what a player's grants are written to (kiln.world.travel) and whether the player is mounted, in place
    /// of the game.</summary>
    internal static IGame? GameOverride;

    internal interface IGame
    {
        bool Grant(EntityId player, uint grants);
        bool Mounted(EntityId player);
        bool Tell(EntityId player, uint grants);
    }

    private sealed class Real : IGame
    {
        public static readonly Real Instance = new();

        public bool Grant(EntityId player, uint grants)
        {
            var t = TravelNative.T;
            return t != null && t->Set(0, player.Value, grants) == TravelNative.Ok;  // owner 0: Kiln's own grants
        }

        public bool Mounted(EntityId player) => Teleport.CanTravel(player).Mounted;

        public bool Tell(EntityId player, uint grants)
        {
            bool host;
            try
            {
                host = Client.IsHosting && Client.LocalPlayer == player;
            }
            catch (Exception)
            {
                host = false;
            }
            return host ? SetLocal(grants) : RulesNet.SendTravel(player, new TravelMsg(grants));
        }
    }

    private static IGame Game => GameOverride ?? Real.Instance;

    /// <summary>One player's grants, on the server's tick thread: <paramref name="set"/> is what kiln.world.travel holds for
    /// them and <paramref name="told"/> what their game was last told. A player on a creature keeps them in
    /// kiln.world.travel (which ignores them for a rider) and their game is told none.</summary>
    internal static void Step(EntityId player, EffectiveRules rules, ref uint set, ref uint told)
    {
        var want = GrantsOf(rules);
        if (want == 0 && set == 0 && told == 0) return;
        var game = Game;
        if (set != want && game.Grant(player, want)) set = want;
        var theirs = want & CheckGrants;
        if (theirs != 0 && game.Mounted(player)) theirs = 0;
        if (theirs != told && game.Tell(player, theirs)) told = theirs;
    }

    /// <summary>The player left, or their rules ended: nothing of theirs stays.</summary>
    internal static void Forget(EntityId player, ref uint set, ref uint told)
    {
        Step(player, EffectiveRules.None(player), ref set, ref told);
        set = told = 0;  // a game that is gone cannot be told; its own disconnect takes its grants back
    }

    // ---------------------------------------------------------------------------------------- client ------

    private static readonly object Lock = new();
    private static uint _local;

    /// <summary>This game's own player's grants (the map and the prediction ask the game's check themselves).</summary>
    internal static bool SetLocal(uint grants)
    {
        lock (Lock)
        {
            if (grants == _local) return true;
            var t = TravelNative.T;
            if (t == null) return grants == 0;
            var parts = t->Parts();
            var can = (parts & TravelNative.GrantPart) == 0 ? 0u
                : (parts & TravelNative.GlidePart) == 0 ? grants & ~TravelNative.WhileGliding : grants;
            if (t->SetLocal(0, can) != TravelNative.Ok) return false;
            _local = grants;
            RulesRuntime.Log(LogLevel.Info, $"local player's travel rules: 0x{can:x}");
            return true;
        }
    }

    internal static void OnMessage(TravelMsg m)
    {
        try
        {
            if (Client.IsHosting) return;
        }
        catch (Exception)
        {
            // no kiln.client
        }
        SetLocal(m.Grants & CheckGrants);
    }
}

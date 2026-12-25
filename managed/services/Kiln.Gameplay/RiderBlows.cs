// SPDX-License-Identifier: MIT
// Blows as on the ground for somebody in a seat that asks for it (RideSeat.GroundBlows, since 0.2.0-dev.33.31;
// docs/re/player-state.md "Blows from a seat"). The game picks a weapon's move by the bit for standing on the ground. A seated
// player counts as falling, so a held key gives the move for the air where it would give the heavy blow, and after one blow in
// the air no other comes until they stand. While a key of a blow is down, and only for the one game program that picks the
// move, such a rider has that bit, and the game's count of blows in the air goes back to 0. The server and the rider's own
// game, which runs the program ahead of it, both do this.
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Kiln;

internal static class RiderBlows
{
    /// <summary>The handshake property of a game that does this for its own player.</summary>
    internal const string Property = "kiln.rides.blows";
    internal const string Program = "player_control_action_sequence", Actor = "Actor", Input = "PlayerInput", State = "PlayerState";
    private const string Without = "somebody seated strikes as in the air";
    private const long Forgets = 5000;  // milliseconds, as a screen does (SeatedRiders)

    /// <summary>Where the game keeps what somebody is in, one bit each, with the bit for standing on the ground; which keys
    /// they hold, with those of a blow and those of a weapon's own skill; and its count of their blows in the air.</summary>
    internal sealed record Layout(int States, ulong Ground, int Keys, ulong Blow, ulong Skill, int Count)
    {
        internal static Layout? Read(Func<string, GameType?> find)
        {
            if (find("keen::ecs::" + Actor)?.Field("currentState") is not { } states || states.Type.Resolved.Size != 8 || // kiln-game-value: not a game value: the width of a ulong
                find("keen::ecs::" + Input)?.Field("fromClient") is not { } client ||
                find("keen::ecs::ClientPlayerInputData")?.Field("digitalInput") is not { } held || held.Type.Resolved.Size != 8 || // kiln-game-value: not a game value: the width of a ulong
                find("keen::ecs::" + State)?.Field("airborneMeleeAttacksCount") is not { } count || count.Type.Resolved.Size != 1)
                return null;
            var keys = find("keen::ecs::PlayerInputType");
            ulong ground = Bits(find("keen::actor::StateFlag"), "Grounded"), blow = Bits(keys, "MainhandAction"),
                skill = Bits(keys, "SpecialAbility");
            return ground != 0 && blow != 0 && skill != 0
                ? new(states.Offset, ground, client.Offset + held.Offset, blow, skill, count.Offset) : null;
        }

        // The value of that name, and for a key those of its tap, hold and release.
        private static ulong Bits(GameType? names, string name)
        {
            ulong bits = 0;
            if (names is { Kind: GameTypeKind.Enum })
                foreach (var (value, bit) in names.EnumValues)
                    if (bit is >= 0 and < 64 && (value == name || value.StartsWith(name + "_", StringComparison.Ordinal)))
                        bits |= 1UL << (int)bit;
            return bits;
        }
    }

    /// <summary>One world's run of the program: who has the bit from Kiln between its two stages.</summary>
    internal sealed class Stance
    {
        private readonly ConcurrentDictionary<EntityId, byte> _put = new();
        private volatile bool _takesOff;  // the stage after the program runs: without it nothing is put there

        /// <summary>Somebody has the bit: what takes it off has to run, whoever still sits.</summary>
        internal bool Holds => !_put.IsEmpty;

        /// <summary>Before the program. A weapon's own skill is left out: the game has some for the ground alone, a leap for
        /// one.</summary>
        /// <param name="sits">They sit in a seat that asks for it. False: only what is still owed is done.</param>
        internal void Before(EntityId who, bool sits, ref byte actor, in byte input, Layout at)
        {
            if (Took(who))
            {
                TakeOff(ref actor, at);  // what follows the program didn't run the last time
                _takesOff = false;
            }
            if (!sits || !_takesOff) return;
            var keys = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref Unsafe.AsRef(in input), at.Keys));
            if ((keys & at.Blow) == 0 || (keys & at.Skill) != 0) return;
            ref var states = ref Unsafe.Add(ref actor, at.States);
            var now = Unsafe.ReadUnaligned<ulong>(ref states);
            if ((now & at.Ground) != 0) return;  // theirs already
            _put[who] = 1;
            Unsafe.WriteUnaligned(ref states, now | at.Ground);
        }

        /// <summary>After it: true when <paramref name="who"/> has the bit from <see cref="Before"/>.</summary>
        internal bool Owes(EntityId who)
        {
            _takesOff = true;
            return Took(who);
        }

        private bool Took(EntityId who) => !_put.IsEmpty && _put.TryRemove(who, out _);

        /// <summary>Takes it off again. What else the program changed stays.</summary>
        internal static void TakeOff(ref byte actor, Layout at)
        {
            ref var states = ref Unsafe.Add(ref actor, at.States);
            Unsafe.WriteUnaligned(ref states, Unsafe.ReadUnaligned<ulong>(ref states) & ~at.Ground);
        }
    }

    // The server: who gets it, told every two seconds by the seats and forgotten five after the last time.
    private static readonly ConcurrentDictionary<EntityId, long> Served = new();

    private static readonly SeatStages Server = new(Program, WorldKind.Server,
        static () => Ready(Server, static () => !Served.IsEmpty, Serves), Without);

    private static readonly SeatStages Screen = new(Program, WorldKind.Prediction,
        static () => Ready(Screen, static () => SeatedRiders.Any, Told), Without);

    /// <summary>Whether that player's own game does this too: it predicts their blows. One with an older Kiln, or none, keeps
    /// the game's own, and so does the server for them.</summary>
    internal static Func<EntityId, bool> Plays = static rider =>
        Game.IsHostPlayer(rider) ? Able.Length > 0 : Network.Available && Does(Network.PeerOf(rider));

    /// <summary>A peer without the property has an older Kiln, or none. Nobody's game at all is a bot of a lab's: no other
    /// side works out their blows.</summary>
    internal static bool Does(NetPeer? game) => game is null || game.Properties.GetValueOrDefault(Property) == "1";

    /// <summary>The property's value here, as the handshake is made: empty where this game can't. What isn't known yet counts
    /// as yes, and kiln.log says so if it turns out otherwise (<see cref="SeatStages"/>).</summary>
    internal static string Able =>
        Capabilities.Get(Systems.PredictionCapability) is { State: CapabilityState.Unavailable, Reason: not (CapabilityReason.Unknown or CapabilityReason.Session) } ||
        Capabilities.IsHeld(Systems.PredictionCapability) || (GameTypes.Available && Layout.Read(GameTypes.Find) is null) ? "" : "1";

    /// <summary>Server, tick thread: what the seats tell the players near, for this side's own stage.</summary>
    internal static void Serve(RiderSeated seated)
    {
        if (!seated.Strikes || !Plays(seated.Rider))
        {
            Served.TryRemove(seated.Rider, out _);
            return;
        }
        Served[seated.Rider] = SeatedRiders.Now() + Forgets;
        Server.Want();
    }

    /// <summary>A player's own game, after <see cref="SeatedRiders.Heard"/>: it works out the blows of its own player
    /// alone.</summary>
    internal static void Heard(RiderSeated seated)
    {
        if (seated.Sound && seated.Strikes && SeatedRiders.Own(seated.Rider)) Screen.Want();
    }

    /// <summary>The server has <paramref name="rider"/> strike as on the ground.</summary>
    internal static bool Serves(EntityId rider) => Served.TryGetValue(rider, out var until) && until > SeatedRiders.Now();

    private static bool Told(EntityId rider) => SeatedRiders.Sits(rider, out var flags) && (flags & RiderSeated.GroundBlows) != 0;

    private static Action<ProgramWrap>? Ready(SeatStages stages, Func<bool> anybody, Func<EntityId, bool> rides) =>
        GameTypes.Available && Layout.Read(GameTypes.Find) is { } at ? wrap => Add(wrap, stages, anybody, rides, at) : null;

    internal static void Add(ProgramWrap wrap, SeatStages stages, Func<bool> anybody, Func<EntityId, bool> rides, Layout at)
    {
        var stance = new Stance();
        // Once either stage is off, the other only finishes what is owed.
        wrap.When(_ => (!stages.Off && anybody()) || stance.Holds)
            .BeforeEach((ref EntityView e) =>
            {
                var sits = !stages.Off && rides(e.Entity);
                if ((!sits && !stance.Holds) || !e.Has(Actor) || !e.Has(Input)) return;
                // Through what is read: the bit is gone again after the program, and nobody is to hear of it as a change.
                stance.Before(e.Entity, sits, ref Unsafe.AsRef(in e.Read<byte>(Actor)), in e.Read<byte>(Input), at);
                if (!sits) return;
                stages.Met();
                // The game takes no blow and no skill of a blade while it has counted one in the air. Marked, as the game's own
                // write: the player's own game starts from what the server sends.
                if (e.Has(State) && Unsafe.Add(ref Unsafe.AsRef(in e.Read<byte>(State)), at.Count) != 0)
                    Unsafe.Add(ref e.Write<byte>(State), at.Count) = 0;
            })
            .AfterEach((ref EntityView e) =>
            {
                if (stance.Owes(e.Entity)) Stance.TakeOff(ref Unsafe.AsRef(in e.Read<byte>(Actor)), at);
            });
    }
}

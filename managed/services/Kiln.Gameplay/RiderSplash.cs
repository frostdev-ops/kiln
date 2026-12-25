// SPDX-License-Identifier: MIT
// No splashes for somebody in a seat, on each player's own game (since 0.2.0-dev.33.31; docs/re/player-state.md "Water and
// somebody seated"). The game splashes for whoever counts as falling and has the water's surface within a metre of their hips,
// every time they go down after they went up, and a seated rider counts as falling for the whole ride: on a mount that bobs
// that is a splash with every step. So before the game's program looks at somebody seated, what it remembers of the last frame
// is made to say: in the same state as now, and not coming down.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

internal static class RiderSplash
{
    private const string Water = "ClientWaterFx", Moves = "DynamicNetworkLocomotion";

    /// <summary>Where the two components keep what is read and written here, by the running build's own reflection.</summary>
    /// <param name="Waiting">The flags of a splash that is still to come.</param>
    internal sealed record Layout(int Size, int LastY, int LastState, int Flags, byte Waiting, int State)
    {
        internal static Layout? Read(Func<string, GameType?> find)
        {
            if (find("keen::ecs::" + Water) is not { Kind: GameTypeKind.Struct, Size: > 0 and <= 64 } water ||
                water.Field("lastYPosition") is not { Type.Size: 4 } height || water.Field("lastState") is not { Type.Size: 1 } last ||
                water.Field("flags") is not { Type.Size: 1 } flags ||
                find("keen::ecs::ClientWaterFxFlag") is not { Kind: GameTypeKind.Enum } names ||
                find("keen::ecs::" + Moves)?.Field("state") is not { Type.Size: 1 } state) return null;
            int waiting = 0, named = 0;
            foreach (var (name, bit) in names.EnumValues)
                if (name is "PlayJumpFx" or "JumpIn" && bit is >= 0 and < 8) (waiting, named) = (waiting | 1 << (int)bit, named + 1);
            return named == 2 ? new(water.Size, height.Offset, last.Offset, flags.Offset, (byte)waiting, state.Offset) : null;
        }
    }

    private static readonly SeatStages Stages = new("water_fx", WorldKind.Client, Ready, "somebody seated may splash near water");

    // The game has the water of its own player in any case, and that of others only while it has their bodies.
    internal static void Want(EntityId rider) => Stages.Want(meets: SeatedRiders.Own(rider));

    /// <summary>One frame of somebody seated, before the game's program: no lower than now before, the same state, and no
    /// splash waiting.</summary>
    internal static void Still(Span<byte> water, byte state, Layout at)
    {
        MemoryMarshal.Write(water[at.LastY..], float.NegativeInfinity);
        water[at.LastState] = state;
        water[at.Flags] &= (byte)~at.Waiting;
    }

    private static Action<ProgramWrap>? Ready()
    {
        if (!GameTypes.Available || Layout.Read(GameTypes.Find) is not { } at) return null;
        return wrap => wrap.When(static _ => SeatedRiders.Any).BeforeEach((ref EntityView e) =>
        {
            if (!SeatedRiders.Sits(e.Entity, out _)) return;
            Stages.Met();
            var state = Unsafe.Add(ref Unsafe.AsRef(in e.Read<byte>(Moves)), at.State);
            // The game's own program writes this component unmarked: it is this screen's alone.
            Still(MemoryMarshal.CreateSpan(ref e.WriteUnmarked<byte>(Water), at.Size), state, at);
        });
    }
}

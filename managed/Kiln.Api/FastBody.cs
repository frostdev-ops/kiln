// SPDX-License-Identifier: MIT
using System.Numerics;

namespace Kiln;

/// <summary>A body in fast flight, as the effect and sound relays see it (Kiln.Vfx, Kiln.Audio; since 0.2.0-dev.33.31). A message
/// that ties an effect or a sound to a body carries the body's place at its start. A client shows a moving body some way from that
/// place, and somebody outside the radius at that moment never gets it, though the body may be with them seconds later. From
/// <see cref="From"/> on, the client's check and the send radius grow with the speed. A body slower than that is treated as
/// before, and nothing more is sent for it.</summary>
internal static class FastBody
{
    /// <summary>Metres a second. Below it the game's creatures on foot, and half a second of travel stays within the 10 m a client
    /// allows.</summary>
    public const float From = 20f;

    /// <summary>The most speed counted: a wider check would no longer tell one body from another.</summary>
    public const float Cap = 100f;

    /// <summary>Seconds of the body's travel: added to the 10 m of the client's check, and to the default send radius.</summary>
    public const float CheckLead = 0.5f, ReachLead = 4f;

    /// <summary>The speed counted for a velocity: 0 below <see cref="From"/> or when it says nothing.</summary>
    public static float Speed(Vector3 velocity)
    {
        var v = velocity.Length();
        return float.IsFinite(v) && v >= From ? MathF.Min(v, Cap) : 0;
    }

    /// <summary>What the message carries: the metres a client allows between its body and the sent place, or 0 for the usual
    /// <paramref name="standing"/> ones.</summary>
    public static float Check(float speed, float standing) => speed > 0 ? standing + speed * CheckLead : 0;

    /// <summary>The metres a client allows, from what a message carried.</summary>
    public static float Allowed(float carried, float standing) =>
        float.IsFinite(carried) && carried > standing ? MathF.Min(carried, standing + Cap * CheckLead) : standing;
}

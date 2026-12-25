// SPDX-License-Identifier: MIT
// Mirror of native/core/abi/services/kiln_world_travel.h (kiln.world.travel v1, since 1.0).
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class TravelNative
{
    public const string Service = "kiln.world.travel";
    public const uint Version = 1;
    public const string Capability = "world.travel_rules";
    public const string GlideCapability = "world.travel_rules.glide";
    public const string CastCapability = "world.travel_casts";
    public const int Ok = 0;

    // grants
    public const uint FromShroud = 1u << 0, WhileFalling = 1u << 1, UnderWater = 1u << 2, WhileGliding = 1u << 3,
        WaitForGround = 1u << 4;

    // parts
    public const uint GrantPart = 1u << 0, GlidePart = 1u << 1, CheckPart = 1u << 2, CastPart = 1u << 3, WaitPart = 1u << 4;

    // a cast's flags, and the request's
    public const uint CastFromGame = 1u << 0, CastHasTarget = 1u << 1, CastChanged = 1u << 2;
    public const uint CastReplace = 1u << 0, CastRespectRules = 1u << 1, CastFindGround = 1u << 2, CastFaceYaw = 1u << 3,
        CastWaitForGround = 1u << 4, CastLandAnyway = 1u << 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct Check  // 24 bytes
    {
        public uint Size, Known, Refused, GameRefused, Grants, Mounted;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CastRequest  // 48 bytes
    {
        public uint Size, Flags, Player;
        public float YawDeg;
        public WorldNative.Vec3 Target;
        public uint WaitMs, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CastRecord  // 80 bytes
    {
        public uint Size, State;
        public ulong Id;
        public uint Player, Flags, End, Refusal;
        public WorldNative.Vec3 Target, From;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint> Parts;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, int> Set;
        public delegate* unmanaged[Cdecl]<ulong, uint, int> SetLocal;
        public delegate* unmanaged[Cdecl]<uint, Check*, int> Read;
        public delegate* unmanaged[Cdecl]<ulong, CastRequest*, ulong*, int> Cast;
        public delegate* unmanaged[Cdecl]<ulong, CastRecord*, int> CastRead;
        public delegate* unmanaged[Cdecl]<uint, CastRecord*, int> CastOf;
        public delegate* unmanaged[Cdecl]<ulong, WorldNative.Vec3*, int> CastSetTarget;
        public delegate* unmanaged[Cdecl]<ulong, int> CastCancel;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<CastRecord*, void*, void>, void*, int> CastWatch;
    }

    private static Table* _table;

    /// <summary>The table when it is here and complete, else null. Looked up again while it is missing.</summary>
    public static Table* T
    {
        get
        {
            if (_table != null) return _table;
            var t = Services.Get<Table>(Service, Version);
            return t != null && t->Header.Size >= (uint)sizeof(Table) ? _table = t : null;
        }
    }

    /// <summary>Tests: look the table up again.</summary>
    internal static void Forget() => _table = null;

    /// <summary>The parts that work on this build (0 without the table).</summary>
    public static uint Parts => T is var t && t != null ? t->Parts() : 0;
}

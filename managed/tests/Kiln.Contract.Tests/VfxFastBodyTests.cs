// SPDX-License-Identifier: MIT
using System.Numerics;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>A relayed effect on a body in fast flight (since 0.2.0-dev.33.31): it goes to those the body reaches within
/// seconds, a client allows the body to be farther from the sent place, and an effect that lasts is not left at a place the
/// body has left. A slow or standing body changes nothing, not even the message's bytes.</summary>
public sealed unsafe class VfxFastBodyTests : FakeTableTest
{
    private static readonly EntityId Beast = new(0x500);
    private static readonly Guid Trail = new("6b1f0c55-0a4e-4d38-9d55-2f7f1d0a0c01");
    private static readonly List<(uint Flags, float Verify)> Plays = [];
    private readonly List<(float Near, float Far, VfxRelay.PlayMsg Play)> _near = [];

    private static byte* _type;
    private static NativeStr _typeName, _root;

    // kiln.types with the game's slot enum, as far as attaching at the root needs it
    private void Slots()
    {
        _type = Alloc<byte>();
        _typeName = Text(VfxSlots.Type);
        _root = Text(nameof(Slot.Root));
        var t = Alloc<TypesNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(TypesNative.Table), Version = 1 };
        t->TypeByName = &ByName;
        t->TypeInfo = &Info;
        t->TypeEnum = &EnumValue;
        Backend.Tables["kiln.types"] = (nint)t;
    }

    private NativeStr Text(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var p = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)bytes.Length);
        bytes.CopyTo(new Span<byte>(p, bytes.Length));
        return new NativeStr { Ptr = p, Len = (nuint)bytes.Length };
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void* ByName(NativeStr name) => name.ToString() == VfxSlots.Type ? _type : null;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Info(void* type, TypesNative.TypeInfo* info)
    {
        info->Name = info->QualifiedName = _typeName;
        info->TypeSize = 1;
        info->Kind = (byte)GameTypeKind.Enum;
        info->FieldCount = 1;
        return 0;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int EnumValue(void* type, uint index, NativeStr* name, long* value)
    {
        if (index != 0) return 2;
        (*name, *value) = (_root, 0);
        return 0;
    }

    public VfxFastBodyTests()
    {
        Plays.Clear();
        Swap(typeof(VfxRelay), nameof(VfxRelay.NowOverride), 1000.0);
        Swap(typeof(Client), "_table", null);  // a dedicated server: no kiln.client
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FakeStatus(VfxNative.Status* s)
    {
        s->Flags = VfxNative.HasPlay | VfxNative.HasGuard | VfxNative.HasStrictAttach;
        return VfxNative.Ok;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static uint FakePlay(ulong owner, VfxNative.Play* p)
    {
        Plays.Add((p->Flags, p->VerifyRadius));
        return (uint)(100 + Plays.Count);
    }

    private void Flies(float speed)
    {
        Swap(typeof(VfxRelay), nameof(VfxRelay.VelocityOverride), (Func<EntityId, Vector3?>)(e => e == Beast ? new Vector3(0, 0, speed) : null));
        Swap(typeof(VfxRelay), nameof(VfxRelay.NearOverride), (Action<float, float, VfxRelay.PlayMsg>)((near, far, m) => _near.Add((near, far, m))));
    }

    private void Send(byte kind, EntityId entity, float radius, long lifetimeNs = 0) =>
        VfxRelay.Play(kind, Trail, new WorldPosition(1, 2, 3), null, 1f, entity, Slot.Root, default, lifetimeNs, null, radius, EntityId.None);

    [Theory]
    [InlineData(0f, 0f, 120f, 0f)]
    [InlineData(19f, 0f, 120f, 0f)]
    [InlineData(50f, 0f, 320f, 35f)]
    [InlineData(500f, 0f, 520f, 60f)]  // counted as 100 m/s
    [InlineData(50f, 30f, 30f, 35f)]   // a radius the mod gives stays the mod's
    public void An_effect_tied_to_a_fast_body_goes_farther_and_allows_the_body_to_be_farther_off(float speed, float radius, float near, float check)
    {
        Flies(speed);
        Send(VfxRelay.KindOn, Beast, radius);
        var sent = Assert.Single(_near);
        Assert.Equal((near, near, check), (sent.Near, sent.Far, sent.Play.Check));
    }

    // An older client leaves what lasts at the place in the message: past the usual 120 m it goes out under an id such a client drops
    [Theory]
    [InlineData(0f, 0f, 120f, 120f)]
    [InlineData(50f, 0f, 120f, 320f)]
    [InlineData(50f, 200f, 200f, 200f)]  // a radius the mod gives stays the mod's, for every client
    public void An_effect_that_lasts_goes_farther_only_to_clients_that_know_a_fast_body(float speed, float radius, float near, float far)
    {
        Flies(speed);
        Send(VfxRelay.KindOn, Beast, radius, -1);
        Send(VfxRelay.KindOn, Beast, radius, 30_000_000_000L);
        Assert.Equal(2, _near.Count);
        Assert.All(_near, sent => Assert.Equal((near, far), (sent.Near, sent.Far)));
    }

    [Fact]
    public void An_effect_at_a_place_is_as_before()
    {
        Flies(50);
        Send(VfxRelay.KindAt, EntityId.None, 0, -1);
        var sent = Assert.Single(_near);
        Assert.Equal((120f, 120f, 0f), (sent.Near, sent.Far, sent.Play.Check));
    }

    private static VfxRelay.PlayMsg Message(float check) =>
        new(VfxRelay.KindOn, Trail, new WorldPosition(1, 2, 3), Quaternion.Identity, 1f, Beast, 0, default, default, Quaternion.Identity, -1,
            VfxCore.RemoteBit | 7, [], check);

    [Fact]
    public void A_play_says_how_far_off_the_body_may_be_only_when_the_body_is_fast()
    {
        var w = new NetWriter();
        VfxRelay.EncodePlay(Message(0), w);
        var f = new NetWriter();
        VfxRelay.EncodePlay(Message(35), f);
        Assert.Equal(w.WrittenSpan.Length + 4, f.WrittenSpan.Length);
        Assert.True(f.WrittenSpan.StartsWith(w.WrittenSpan));  // a client from before reads the same first bytes
        var r = new NetReader(w.WrittenSpan);
        Assert.Equal(0f, VfxRelay.DecodePlay(ref r).Check);
        var r2 = new NetReader(f.WrittenSpan);
        Assert.Equal(35f, VfxRelay.DecodePlay(ref r2).Check);
    }

    [Theory]
    [InlineData(0f, -1L, true, 10f)]                   // slow: attach, or at the sent place
    [InlineData(35f, 0L, true, 35f)]                   // fast, one shot: attach, or at the sent place
    [InlineData(35f, -1L, false, 35f)]                 // fast, until stopped: attach or nothing
    [InlineData(35f, 30_000_000_000L, false, 35f)]     // fast, for 30 s: the same
    [InlineData(1e9f, 0L, true, 60f)]
    public void The_client_ties_the_effect_within_what_the_play_allows(float check, long lifetime, bool atThePlace, float verify)
    {
        var t = Alloc<VfxNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(VfxNative.Table), Version = 1 };
        t->GetStatus = &FakeStatus;
        t->Play = &FakePlay;
        Swap(typeof(VfxNative), "_table", Box(t));
        Slots();
        VfxRelay.Loopback(Trail, new WorldPosition(1, 2, 3), 1f, Beast, Slot.Root, default, lifetime, null, check);
        var play = Assert.Single(Plays);
        const uint tied = VfxNative.On | VfxNative.Verify;
        Assert.Equal(atThePlace ? tied | VfxNative.At : tied, play.Flags & (tied | VfxNative.At));
        Assert.Equal(verify, play.Verify);
    }
}

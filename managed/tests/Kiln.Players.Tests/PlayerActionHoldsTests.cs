// SPDX-License-Identifier: MIT
// Unit tests for Kiln.Players' wider PlayerActions (Attack, Cast, Block, UseItem, All), Player.HoldActionsWith,
// PlayerActionHold readback (Actions, InProgress), native table layout, Cut vs LetFinish flags, older-table fallback,
// and AcquireForService without a running game.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.PlayerTests;

[Collection("player-action-holds")]
public sealed unsafe class PlayerActionHoldsTests : IDisposable
{
    private static int _statusRc, _acquireRc, _installedRc;
    private static uint _lastEntity, _lastFlags, _installedVal;
    private static ulong _lastOwner, _lastStamp, _lastReleasedHandle, _nextHandle;
    private static PlayerActions _lastActions, _available, _held;
    private static string _reason = "";
    private static int _acquireCalls, _acquireExCalls, _releaseCalls;
    private static readonly PlayerActionHoldsNative.AcquireExTable* FullTable = MakeTable(withEx: true);
    private static readonly PlayerActionHoldsNative.AcquireExTable* OldTable = MakeTable(withEx: false);

    private readonly ModContext? _savedMod = ModContext.CurrentMod;
    private readonly ModContext _testMod;

    private static PlayerActionHoldsNative.AcquireExTable* MakeTable(bool withEx)
    {
        var size = withEx ? sizeof(PlayerActionHoldsNative.AcquireExTable) : sizeof(PlayerActionHoldsNative.InstalledTable);
        var t = (PlayerActionHoldsNative.AcquireExTable*)NativeMemory.AllocZeroed((nuint)size);
        t->Base.Base.Header = new ServiceHeader { Size = (uint)size, Version = 1 };
        t->Base.Base.Status = &FakeStatus;
        t->Base.Base.Acquire = &FakeAcquire;
        t->Base.Base.Release = &FakeRelease;
        t->Base.IsInstalled = &FakeIsInstalled;
        if (withEx) t->AcquireEx = &FakeAcquireEx;
        return t;
    }

    private static void Put(byte* dst, int cap, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        var n = Math.Min(b.Length, cap - 1);
        for (var i = 0; i < n; i++) dst[i] = b[i];
        dst[n] = 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(uint entity, ulong stamp, PlayerActions actions, PlayerActionHoldsNative.NativeStatus* outStatus)
    {
        _lastEntity = entity;
        _lastStamp = stamp;
        _lastActions = actions;
        if (outStatus->Size < 176) return 1;
        if (_statusRc != 0) return _statusRc;
        outStatus->Available = _available & actions;
        outStatus->Held = _held;
        Put(outStatus->Reason, 160, _reason);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeAcquire(ulong owner, uint entity, ulong stamp, PlayerActions actions, ulong* handle)
    {
        _acquireCalls++;
        _lastOwner = owner;
        _lastEntity = entity;
        _lastStamp = stamp;
        _lastActions = actions;
        _lastFlags = 0;
        if (_acquireRc != 0) return _acquireRc;
        *handle = ++_nextHandle;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeAcquireEx(ulong owner, uint entity, ulong stamp, PlayerActions actions, uint flags, ulong* handle)
    {
        _acquireExCalls++;
        _lastOwner = owner;
        _lastEntity = entity;
        _lastStamp = stamp;
        _lastActions = actions;
        _lastFlags = flags;
        if (_acquireRc != 0) return _acquireRc;
        *handle = ++_nextHandle;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRelease(ulong owner, ulong handle)
    {
        _releaseCalls++;
        _lastOwner = owner;
        _lastReleasedHandle = handle;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeIsInstalled(ulong owner, ulong handle, uint* outVal)
    {
        _lastOwner = owner;
        if (_installedRc != 0) return _installedRc;
        *outVal = _installedVal;
        return 0;
    }

    private static Player MakePlayer(uint entity = 3) => new()
    {
        Entity = new EntityId(entity),
        Slot = (int)entity - 1,
        Handle = 64 + entity - 1,
        JoinedStep = 42,
        State = PlayerState.InGame,
        Name = "Alder",
    };

    public PlayerActionHoldsTests()
    {
        _statusRc = _acquireRc = _installedRc = 0;
        _lastEntity = _lastFlags = 0;
        _installedVal = 1;
        _lastOwner = _lastStamp = _lastReleasedHandle = _nextHandle = 0;
        _lastActions = PlayerActions.None;
        _available = PlayerActions.All;
        _held = PlayerActions.None;
        _reason = "";
        _acquireCalls = _acquireExCalls = _releaseCalls = 0;
        PlayerActionHoldsNative.UseTable(&FullTable->Base.Base);
        var info = new ModInfo("holds-test", "holds-test", "1.0.0", "");
        _testMod = HostAccess.CreateContext(info, 777, "");
        ModContext.CurrentMod = _testMod;
    }

    public void Dispose()
    {
        PlayerActionHoldsNative.UseTable(null);
        ModContext.CurrentMod = _savedMod;
        _testMod.Retire();
    }

    [Fact]
    public void Native_table_and_status_layouts_match_the_C_header()
    {
        Assert.Equal(176, sizeof(PlayerActionHoldsNative.NativeStatus));
        Assert.Equal(16, (int)Marshal.OffsetOf<PlayerActionHoldsNative.NativeStatus>(nameof(PlayerActionHoldsNative.NativeStatus.Reason)));
        Assert.Equal(32, sizeof(PlayerActionHoldsNative.NativeTable));
        Assert.Equal(40, sizeof(PlayerActionHoldsNative.InstalledTable));
        Assert.Equal(48, sizeof(PlayerActionHoldsNative.AcquireExTable));
        Assert.Equal(40, (int)Marshal.OffsetOf<PlayerActionHoldsNative.AcquireExTable>(nameof(PlayerActionHoldsNative.AcquireExTable.AcquireEx)));
    }

    [Fact]
    public void PlayerActions_preserves_existing_bits_and_appends_combat_and_item_bits()
    {
        Assert.Equal(0u, (uint)PlayerActions.None);
        Assert.Equal(1u, (uint)PlayerActions.Movement);
        Assert.Equal(2u, (uint)PlayerActions.Glider);
        Assert.Equal(4u, (uint)PlayerActions.Dodge);
        Assert.Equal(8u, (uint)PlayerActions.Building);
        Assert.Equal(16u, (uint)PlayerActions.Attack);
        Assert.Equal(32u, (uint)PlayerActions.Cast);
        Assert.Equal(64u, (uint)PlayerActions.Block);
        Assert.Equal(128u, (uint)PlayerActions.UseItem);
        Assert.Equal(255u, (uint)PlayerActions.All);
    }

    [Fact]
    public void HoldActions_and_HoldActionsWith_pass_flags_and_expose_readback()
    {
        var player = MakePlayer(5);
        using (var h = player.HoldActions(PlayerActions.Attack | PlayerActions.Cast))
        {
            Assert.Equal(PlayerActions.Attack | PlayerActions.Cast, h.Actions);
            Assert.Equal(PlayerActionHoldInProgress.LetFinish, h.InProgress);
            Assert.True(h.IsInstalled);
            Assert.Equal(1, _acquireExCalls);
            Assert.Equal(0u, _lastFlags);
            Assert.Equal(777ul, _lastOwner);
            Assert.Equal(5u, _lastEntity);
            Assert.Equal(PlayerIdentity.StampOf(player), _lastStamp);
        }
        Assert.Equal(1, _releaseCalls);

        var cut = player.HoldActionsWith(PlayerActions.All, new PlayerActionHoldOptions { InProgress = PlayerActionHoldInProgress.Cut });
        Assert.Equal(PlayerActions.All, cut.Actions);
        Assert.Equal(PlayerActionHoldInProgress.Cut, cut.InProgress);
        Assert.Equal(2, _acquireExCalls);
        Assert.Equal(1u, _lastFlags);
        cut.Dispose();
        cut.Dispose(); // idempotent
        Assert.Equal(2, _releaseCalls);

        // Null options defaults to LetFinish
        using var def = player.HoldActionsWith(PlayerActions.Block | PlayerActions.UseItem);
        Assert.Equal(PlayerActionHoldInProgress.LetFinish, def.InProgress);
        Assert.Equal(0u, _lastFlags);
    }

    [Fact]
    public void Older_native_table_handles_LetFinish_and_refuses_Cut_honestly()
    {
        PlayerActionHoldsNative.UseTable(&OldTable->Base.Base);
        var player = MakePlayer();
        using var letFinish = player.HoldActionsWith(PlayerActions.Movement);
        Assert.Equal(1, _acquireCalls);
        Assert.Equal(0, _acquireExCalls);
        Assert.Equal(PlayerActionHoldInProgress.LetFinish, letFinish.InProgress);

        var ex = Assert.Throws<KilnUnavailableException>(() =>
            player.HoldActionsWith(PlayerActions.All, new PlayerActionHoldOptions { InProgress = PlayerActionHoldInProgress.Cut }));
        Assert.Equal(PlayerActionHoldsNative.Service, ex.Capability);
        Assert.Contains("newer kiln-players", ex.Message);
    }

    [Fact]
    public void Validation_and_native_error_codes_throw_clear_exceptions()
    {
        var player = MakePlayer();
        Assert.Throws<ArgumentOutOfRangeException>(() => player.GetActionHoldAvailability(PlayerActions.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => player.HoldActions((PlayerActions)0x100u));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            player.HoldActionsWith(PlayerActions.Attack, new PlayerActionHoldOptions { InProgress = (PlayerActionHoldInProgress)9 }));

        _acquireRc = 3; // Unavailable (e.g. cut gate missing while actions themselves are available)
        _reason = "";
        var cutOff = Assert.Throws<KilnUnavailableException>(() =>
            player.HoldActionsWith(PlayerActions.Attack, new PlayerActionHoldOptions { InProgress = PlayerActionHoldInProgress.Cut }));
        Assert.Contains("cancel gates", cutOff.Message);

        _acquireRc = 2;
        Assert.Throws<InvalidOperationException>(() => player.HoldActions(PlayerActions.Block));
        _acquireRc = 4;
        Assert.Throws<InvalidOperationException>(() => player.HoldActions(PlayerActions.Block));
        _acquireRc = 5;
        Assert.Throws<InvalidOperationException>(() => player.HoldActions(PlayerActions.Block));
        _acquireRc = 6;
        Assert.Throws<InvalidOperationException>(() => player.HoldActions(PlayerActions.Block));
    }

    [Fact]
    public void Status_reads_available_held_and_reason()
    {
        _available = PlayerActions.Attack | PlayerActions.Cast | PlayerActions.Block | PlayerActions.UseItem;
        _held = PlayerActions.Attack;
        _reason = "the player's connection lacks a ready projection for the requested actions";
        var st = MakePlayer().GetActionHoldAvailability(PlayerActions.All);
        Assert.Equal(_available, st.Available);
        Assert.Equal(PlayerActions.Attack, st.Held);
        Assert.Equal(_reason, st.Reason);
    }
}

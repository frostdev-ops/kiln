// SPDX-License-Identifier: MIT
// The player's "auto-collect loose loot" option (PlayerStates.AutoCollectOf / SetAutoCollect / ReleaseAutoCollect).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.PlayerTests;

[Collection("gear visibility")]
public sealed unsafe class PlayerAutoCollectTests : IDisposable
{
    private sealed class TickBackend : IKilnBackend
    {
        public bool TickThread { get; set; } = true;
        public bool ServerWorldThread { get; set; } = true;
        public Dictionary<string, nint> Tables { get; } = new(StringComparer.Ordinal);
        public string Version => "test";
        public bool IsTickThread => TickThread;
        public bool OnServerWorldThread => ServerWorldThread;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => Tables.TryGetValue(name, out var p) ? p : 0;
    }

    private sealed class FakeNative : PlayerAutoCollectRuntime.IBackend
    {
        public int Result;
        public uint State;
        public readonly List<(uint Player, uint Mode)> Sets = [];
        public int Read(EntityId player, out uint state) { state = State; return Result; }
        public int Set(ulong owner, EntityId player, uint mode) { Sets.Add((player.Value, mode)); return Result; }
    }

    private static readonly List<(uint Player, uint Mode)> TableCalls = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TableRead(uint entity, uint* state)
    {
        *state = 3;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TableSet(ulong owner, uint entity, PlayerStates.Native.InputSessionData* session, uint mode)
    {
        TableCalls.Add((entity, mode));
        return session == null ? 0 : 1;
    }

    private readonly IKilnBackend _saved = Backend.Current;
    private readonly TickBackend _tick = new();
    private readonly FakeNative _native = new();

    public PlayerAutoCollectTests()
    {
        Backend.Current = _tick;
        PlayerAutoCollectRuntime.TestBackend = _native;
        TableCalls.Clear();
    }

    public void Dispose()
    {
        PlayerAutoCollectRuntime.TestBackend = null;
        Backend.Current = _saved;
    }

    [Theory]
    [InlineData(0u, false, false, "Auto-collect: off")]
    [InlineData(1u, true, false, "Auto-collect: on")]
    [InlineData(2u, false, true, "Auto-collect: off (set by a mod)")]
    [InlineData(3u, true, true, "Auto-collect: on (set by a mod)")]
    public void The_option_reads_back_with_who_decides(uint state, bool on, bool held, string name)
    {
        _native.State = state;
        var read = PlayerStates.AutoCollectOf(new EntityId(2));
        Assert.Equal(new PlayerAutoCollect(on, held), read);
        Assert.Equal(name, read!.Value.DisplayName);
    }

    [Fact]
    public void A_player_who_is_not_there_reads_null_and_takes_nothing()
    {
        _native.Result = PlayerStates.Native.NotFound;
        Assert.Null(PlayerStates.AutoCollectOf(new EntityId(2)));
        Assert.False(PlayerStates.SetAutoCollect(new EntityId(2), true));
        Assert.False(PlayerStates.ReleaseAutoCollect(new EntityId(2)));
        Assert.Null(PlayerStates.AutoCollectOf(EntityId.None));
    }

    [Fact]
    public void Set_and_release_say_which_way()
    {
        Assert.True(PlayerStates.SetAutoCollect(new EntityId(2), false));
        Assert.True(PlayerStates.SetAutoCollect(new EntityId(2), true));
        Assert.True(PlayerStates.ReleaseAutoCollect(new EntityId(2)));
        Assert.Equal([(2u, 1u), (2u, 2u), (2u, 0u)], _native.Sets);
    }

    [Fact]
    public void Wrong_entity_thread_or_world_is_refused()
    {
        Assert.Throws<ArgumentException>(() => PlayerStates.SetAutoCollect(new EntityId(0x400000), true));
        _tick.ServerWorldThread = false;
        Assert.Throws<InvalidOperationException>(() => PlayerStates.SetAutoCollect(new EntityId(2), true));
        Assert.Empty(_native.Sets);
        _tick.ServerWorldThread = true;
        _native.Result = PlayerStates.Native.WrongThread;
        Assert.Throws<InvalidOperationException>(() => PlayerStates.SetAutoCollect(new EntityId(2), true));
        Assert.Throws<InvalidOperationException>(() => PlayerStates.AutoCollectOf(new EntityId(2)));
        _tick.TickThread = false;
        Assert.Throws<InvalidOperationException>(() => PlayerStates.AutoCollectOf(new EntityId(2)));
    }

    // The native table: the pair sits after the gear calls, and an older kiln-players.dll (a shorter table) has neither.
    [Fact]
    public void The_native_table_is_used_only_when_it_is_long_enough()
    {
        PlayerAutoCollectRuntime.TestBackend = null;
        Assert.Equal(sizeof(PlayerGearVisibilityRuntime.NativeGearReleaseTable) + 2 * sizeof(nint),
            sizeof(PlayerAutoCollectRuntime.NativeTable));
        var table = (PlayerAutoCollectRuntime.NativeTable*)NativeMemory.AllocZeroed((nuint)sizeof(PlayerAutoCollectRuntime.NativeTable));
        try
        {
            table->AutoCollect = &TableRead;
            table->SetAutoCollect = &TableSet;
            _tick.Tables["kiln.playerstate"] = (nint)table;
            table->Release.Gear.Base.Header.Size = (uint)sizeof(PlayerGearVisibilityRuntime.NativeGearReleaseTable);
            Assert.Null(PlayerStates.AutoCollectOf(new EntityId(2)));
            Assert.False(PlayerStates.SetAutoCollect(new EntityId(2), true));
            Assert.Empty(TableCalls);
            table->Release.Gear.Base.Header.Size = (uint)sizeof(PlayerAutoCollectRuntime.NativeTable);
            Assert.Equal(new PlayerAutoCollect(true, true), PlayerStates.AutoCollectOf(new EntityId(2)));
            Assert.True(PlayerStates.SetAutoCollect(new EntityId(2), true));
            Assert.Equal([(2u, 2u)], TableCalls);
        }
        finally
        {
            _tick.Tables.Clear();
            NativeMemory.Free(table);
        }
    }
}

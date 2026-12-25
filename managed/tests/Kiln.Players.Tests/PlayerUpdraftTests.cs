// SPDX-License-Identifier: MIT
// The glider's updraft on a player (PlayerStates.InUpdraft / EndUpdraft, Player.InUpdraft / EndUpdraft; since 1.0). What the
// native side does with the actor and its waiting pushes is native (native/services/rules/updraft_math_test.cpp: which
// pushes are the updraft's).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.PlayerTests;

[Collection("gear visibility")]
public sealed unsafe class PlayerUpdraftTests : IDisposable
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

    private sealed class FakeNative : PlayerUpdraftRuntime.IBackend
    {
        public int Result;
        public uint Lifts, Action;
        public readonly List<(uint Player, bool End)> Calls = [];
        public int Updraft(EntityId player, bool end, out uint lifts, out uint action)
        {
            Calls.Add((player.Value, end));
            (lifts, action) = (Lifts, Action);
            return Result;
        }
    }

    private static readonly List<(uint Player, uint End)> TableCalls = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TableUpdraft(uint entity, uint end, uint* lifts, uint* action)
    {
        TableCalls.Add((entity, end));
        *lifts = 2;
        *action = 0;
        return 0;
    }

    private readonly IKilnBackend _saved = Backend.Current;
    private readonly TickBackend _tick = new();
    private readonly FakeNative _native = new();

    public PlayerUpdraftTests()
    {
        Backend.Current = _tick;
        PlayerUpdraftRuntime.TestBackend = _native;
        TableCalls.Clear();
    }

    public void Dispose()
    {
        PlayerUpdraftRuntime.TestBackend = null;
        Backend.Current = _saved;
    }

    [Theory]
    [InlineData(0u, 0u, false)]
    [InlineData(2u, 0u, true)]  // the action is over, a push is still waiting
    [InlineData(0u, 1u, true)]  // the action runs, its first push is not there yet
    [InlineData(3u, 1u, true)]
    public void An_updraft_is_a_push_or_the_action(uint lifts, uint action, bool there)
    {
        (_native.Lifts, _native.Action) = (lifts, action);
        var player = new Player { Entity = new EntityId(2) };
        Assert.Equal(there, PlayerStates.InUpdraft(player.Entity));
        Assert.Equal(there, player.InUpdraft);
        Assert.Equal(there, PlayerStates.EndUpdraft(player.Entity));
        Assert.Equal(there, player.EndUpdraft());
        Assert.Equal([(2u, false), (2u, false), (2u, true), (2u, true)], _native.Calls);
    }

    [Fact]
    public void A_player_who_is_not_there_has_none()
    {
        (_native.Lifts, _native.Result) = (1, PlayerStates.Native.NotFound);
        Assert.False(PlayerStates.InUpdraft(new EntityId(2)));
        Assert.False(PlayerStates.EndUpdraft(new EntityId(2)));
        Assert.False(PlayerStates.InUpdraft(EntityId.None));
    }

    [Fact]
    public void Wrong_entity_thread_or_world_is_refused()
    {
        Assert.Throws<ArgumentException>(() => PlayerStates.EndUpdraft(new EntityId(0x400000)));
        _tick.ServerWorldThread = false;
        Assert.Throws<InvalidOperationException>(() => PlayerStates.EndUpdraft(new EntityId(2)));
        Assert.Empty(_native.Calls);
        _tick.ServerWorldThread = true;
        _native.Result = PlayerStates.Native.WrongThread;
        Assert.Throws<InvalidOperationException>(() => PlayerStates.EndUpdraft(new EntityId(2)));
        Assert.Throws<InvalidOperationException>(() => PlayerStates.InUpdraft(new EntityId(2)));
        _tick.TickThread = false;
        Assert.Throws<InvalidOperationException>(() => PlayerStates.InUpdraft(new EntityId(2)));
    }

    // The native table: updraft sits after the auto-collect pair, and an older kiln-players.dll has a shorter table.
    [Fact]
    public void The_native_table_is_used_only_when_it_is_long_enough()
    {
        PlayerUpdraftRuntime.TestBackend = null;
        Assert.Equal(sizeof(PlayerAutoCollectRuntime.NativeTable) + sizeof(nint), sizeof(PlayerUpdraftRuntime.NativeTable));
        var table = (PlayerUpdraftRuntime.NativeTable*)NativeMemory.AllocZeroed((nuint)sizeof(PlayerUpdraftRuntime.NativeTable));
        try
        {
            table->Updraft = &TableUpdraft;
            _tick.Tables["kiln.playerstate"] = (nint)table;
            table->AutoCollect.Release.Gear.Base.Header.Size = (uint)sizeof(PlayerAutoCollectRuntime.NativeTable);
            Assert.False(PlayerStates.InUpdraft(new EntityId(2)));
            Assert.False(PlayerStates.EndUpdraft(new EntityId(2)));
            Assert.Empty(TableCalls);
            table->AutoCollect.Release.Gear.Base.Header.Size = (uint)sizeof(PlayerUpdraftRuntime.NativeTable);
            Assert.True(PlayerStates.InUpdraft(new EntityId(2)));
            Assert.True(PlayerStates.EndUpdraft(new EntityId(2)));
            Assert.Equal([(2u, 0u), (2u, 1u)], TableCalls);
        }
        finally
        {
            _tick.Tables.Clear();
            NativeMemory.Free(table);
        }
    }
}

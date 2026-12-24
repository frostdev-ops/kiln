// SPDX-License-Identifier: MIT
// kiln#393: named point pools managed API, persistence record round-trip, ABI struct layout, and client state sync.
using Xunit;

namespace Kiln.PlayerTests;

public sealed class GameSkillPoolsTests : IDisposable
{
    public unsafe void Dispose()
    {
        GameSkillPoolsRuntime.ResetForTests();
        GameNodeUnlockingHost.ResetForTests();
        SkillsNative.UseForTests(null);
    }

    [Fact]
    public void DefineGetRemovePoolAndAssignNodesWithSymmetry()
    {
        GameSkillPoolsRuntime.SpentOverrideForTests = (e, id) => id == "utility" ? 3 : 0;

        GameTree.DefinePool(new GameSkillPool
        {
            Id = "utility",
            DisplayName = "Utility",
            Color = new Color(0x40, 0xc8, 0xff),
            TotalFor = _ => 10,
        });
        GameTree.DefinePool(new GameSkillPool
        {
            Id = "craft",
            TotalFor = _ => 2,
        });

        Assert.Equal(2, GameTree.Pools.Count);
        Assert.Equal("Utility", GameTree.GetPool("utility")!.DisplayName);
        Assert.Equal("craft", GameTree.GetPool("craft")!.DisplayName);  // never null/empty

        GameTree.SetNodePool(0x11223344u, "utility");
        Assert.Equal("utility", GameTree.PoolOf(0x11223344u));

        var pts = GameTree.PoolPoints(new EntityId(7), "utility");
        Assert.NotNull(pts);
        Assert.Equal(10, pts!.Value.Total);
        Assert.Equal(3, pts.Value.Spent);
        Assert.Equal(7, pts.Value.Available);
        Assert.False(pts.Value.OverBudget);

        var all = GameTree.AllPoolPoints(new EntityId(7));
        Assert.Equal(2, all.Count);

        GameTree.SetNodePool(0x11223344u, null);
        Assert.Null(GameTree.PoolOf(0x11223344u));

        Assert.True(GameTree.RemovePool("craft"));
        Assert.False(GameTree.RemovePool("craft"));
        Assert.Single(GameTree.Pools);
    }

    [Fact]
    public void PoolDefinitionAndEditSerializePoolField()
    {
        var def = new GameNodeDefinition
        {
            Guid = Guid.Parse("11111111-2222-3333-4444-555555555555"),
            Name = "test.util",
            From = ["0x00000001"],
            Cost = 2,
            Pool = "utility",
        };
        var defJson = def.ToJson();
        Assert.Equal("utility", defJson["pool"]?.GetValue<string>());

        var edit = new GameNodeEdit(0x81d8b64fu) { Pool = "utility" };
        Assert.Equal("utility", edit.ToJson()["pool"]?.GetValue<string>());

        var clearEdit = new GameNodeEdit(0x81d8b64fu) { Pool = "" };
        Assert.Equal("", clearEdit.ToJson()["pool"]?.GetValue<string>());
    }

    [Fact]
    public unsafe void SavedPoolRecordRoundTripsWithoutLosingRows()
    {
        var rec = new GameSkillPoolsRuntime.SavedPoolRecord();
        rec.Nodes["0x10000001"] =
        [
            new GameSkillPoolsRuntime.SavedPoolRow { Discount = 2, PoolPaid = 2, PoolId = "utility" },
            new GameSkillPoolsRuntime.SavedPoolRow { Discount = 2, PoolPaid = 2, PoolId = "craft" },
        ];
        var rows = GameSkillPoolsRuntime.FromRecord(rec);
        Assert.Equal(2, rows.Length);
        var back = GameSkillPoolsRuntime.ToRecord(rows);
        Assert.Single(back.Nodes);
        Assert.Equal(2, back.Nodes["0x10000001"].Count);
        Assert.Equal("utility", back.Nodes["0x10000001"][0].PoolId);
        Assert.Equal("craft", back.Nodes["0x10000001"][1].PoolId);
        Assert.Equal(2, back.Nodes["0x10000001"][0].Discount);
    }

    [Fact]
    public unsafe void PoolNativeStructSizesMatchAbi()
    {
        // uint32 node (4) + uint16 discount (2) + uint16 pool_paid (2) + char[64] (64) = 72
        Assert.Equal(72, sizeof(SkillsNative.PoolPaid));
        // char[64] + char[64] + int32 total + int32 spent = 136
        Assert.Equal(136, sizeof(SkillsNative.ClientPool));
        // uint32 node (4) + char[64] (64) = 68
        Assert.Equal(68, sizeof(SkillsNative.ClientNodePool));
        // Table10Guard (304) + 15 pointers (120) = 424
        Assert.Equal(424, sizeof(SkillsNative.Table10Pools));
    }

    [Fact]
    public void ClientMessageUpdatesSyncedPoolsAndNodeLookup()
    {
        var msg = new GamePoolsStateMessage(
            [new GamePoolClientEntry("utility", "Utility", 12, 5, "#40c8ff")],
            new Dictionary<string, string> { ["0xabcdef01"] = "utility" },
            TotalDiscount: 5);
        GameSkillPoolsRuntime.OnClientMessage(msg);

        var snap = GameSkillPoolsRuntime.ClientPoolsSnapshot();
        Assert.Single(snap);
        Assert.Equal("Utility", snap[0].DisplayName);
        Assert.Equal(12, snap[0].Total);
        Assert.Equal(5, snap[0].Spent);
        Assert.Equal(7, snap[0].Available);
        Assert.Equal(new Color(0x40, 0xc8, 0xff), snap[0].Color);
        Assert.Equal("utility", GameTree.PoolOf(0xabcdef01u));

        var nodePool = GameSkillPoolsRuntime.ClientPoolForNode(0xabcdef01u);
        Assert.NotNull(nodePool);
        Assert.Equal("Utility", nodePool!.Value.DisplayName);

        GameSkillPoolsRuntime.ForgetClientSide();
        Assert.Empty(GameSkillPoolsRuntime.ClientPoolsSnapshot());
        Assert.Null(GameTree.PoolOf(0xabcdef01u));
    }

    [Fact]
    public void DisplayNameIsNeverNullOnDefaultOrBlankPoolRecords()
    {
        GamePoolPoints def = default;
        Assert.NotNull(def.PoolId);
        Assert.NotNull(def.DisplayName);

        var blankPts = new GamePoolPoints("utility", "   ", 5, 1, null);
        Assert.Equal("utility", blankPts.DisplayName);

        var nullPts = new GamePoolPoints("utility", null!, 5, 1, null);
        Assert.Equal("utility", nullPts.DisplayName);

        var blankEntry = new GamePoolClientEntry("craft", "", 4, 0, null);
        Assert.Equal("craft", blankEntry.DisplayName);

        var nullKnown = new KnownModInfo
        {
            Id = "mod.a",
            DisplayName = null!,
            Version = "1.0.0",
            Loader = ModLoader.Kiln,
            IsEnabled = true,
        };
        Assert.Equal("mod.a", nullKnown.DisplayName);
    }

    [Fact]
    public void SyncClientSendsZeroMessagesWhenUnusedAndSendsSingleClearOnRemoval()
    {
        var sent = new List<GamePoolsStateMessage>();
        GameSkillPoolsRuntime.SendPoolsOverrideForTests = (_, m) => sent.Add(m);
        var player = new EntityId(11);

        // No pools defined, no node pools, 0 discount -> 0 messages sent (even when forced).
        GameSkillPoolsRuntime.SyncClientForPlayer(player, force: true);
        GameSkillPoolsRuntime.SyncClientForPlayer(player, force: false);
        Assert.Empty(sent);

        // Define pool -> message sent.
        GameTree.DefinePool(new GameSkillPool { Id = "utility", DisplayName = "Utility", TotalFor = _ => 6 });
        GameTree.SetNodePool(0x22223333u, "utility");
        GameSkillPoolsRuntime.SyncClientForPlayer(player, force: true);
        Assert.Single(sent);
        Assert.Single(sent[0].Pools);
        Assert.Equal("utility", sent[0].NodePools["0x22223333"]);

        // Remove pool & node assignment -> exactly 1 clear message sent, then 0 afterwards.
        GameTree.RemovePool("utility");
        GameTree.SetNodePool(0x22223333u, null);
        GameSkillPoolsRuntime.SyncClientForPlayer(player, force: true);
        Assert.Equal(2, sent.Count);
        Assert.Empty(sent[1].Pools);
        Assert.Empty(sent[1].NodePools);

        GameSkillPoolsRuntime.SyncClientForPlayer(player, force: true);
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public void ModUnloadRetiresPoolsAndNodeOverridesAndLateCallsDoNothing()
    {
        var tmp = Path.GetTempPath();
        var ctx = new ModContext(new ModInfo("test.poolmod", "Pool Mod", "1.0.0", tmp), new Logger(0), tmp);
        var prev = ModContext.CurrentMod;
        ModContext.CurrentMod = ctx;
        try
        {
            GameTree.DefinePool(new GameSkillPool { Id = "utility", DisplayName = "Utility", TotalFor = _ => 5 });
            GameTree.SetNodePool(0x33445566u, "utility");
            Assert.Single(GameTree.Pools);
            Assert.Equal("utility", GameTree.PoolOf(0x33445566u));

            ctx.Retire();
            // Both pool definitions and code node-pool overrides are retired when the owning mod unloads.
            Assert.Empty(GameTree.Pools);
            Assert.Null(GameTree.PoolOf(0x33445566u));

            // Late calls after unload do nothing and never throw.
            GameTree.DefinePool(new GameSkillPool { Id = "late", DisplayName = "Late", TotalFor = _ => 9 });
            GameTree.SetNodePool(0x33445566u, "late");
            Assert.False(GameTree.RemovePool("utility"));
            GameTree.RefreshPools(new EntityId(7));
            Assert.Empty(GameTree.Pools);
            Assert.Null(GameTree.PoolOf(0x33445566u));
        }
        finally
        {
            ModContext.CurrentMod = prev;
        }
    }
}

// SPDX-License-Identifier: MIT
// The loot a placed container gives (since 1.0): BuildOptions.Loot reaches kiln.build's request, Build.LootOf reads the
// container's components, and undo and redo keep an emptied chest empty. The fake kiln.build table stands in for the
// engine and Build.ReadLootComponent for the world; what the game does with the bytes is tests/prop_loot_test.cpp's
// (the layout) and a running game's (the chest).
using System.Buffers.Binary;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class BuildPropLootTests : IDisposable
{
    private static readonly WorldPosition At = new(32, 52, 32);
    private readonly Func<EntityId, string, byte[]?> _read = Build.ReadLootComponent;
    private readonly Dictionary<(EntityId, string), byte[]> _components = new();

    public void Dispose() => Build.ReadLootComponent = _read;

    private KilnHarness Start()
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness(); kiln.Step(2); FakeBuildTable.Reset();
        Build.ReadLootComponent = (e, c) => _components.GetValueOrDefault((e, c));
        return kiln;
    }

    // actors 93181-93189: Build's history lives for the process, so no other test of this suite may use them
    private static BuildOptions Options(uint actor, PropLoot loot = PropLoot.Template, uint node = 0) =>
        new() { Actor = new EntityId(actor), Loot = loot, LootNode = node };

    private void Container(EntityId e, uint version, uint node, uint? sceneNode = null)
    {
        var r = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(r, version);
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(4), node);
        _components[(e, "RandomLootContainer")] = r;
        if (sceneNode is { } s) _components[(e, "SceneLootNodeId")] = BitConverter.GetBytes(s);
    }

    [Fact]
    public void The_choice_reaches_the_request_and_the_default_asks_for_nothing()
    {
        using var kiln = Start();
        kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: Options(93181)));
        Assert.Equal((0u, 0u), (FakeBuildTable.LastPlaceLoot, FakeBuildTable.LastPlaceLootNode));
        kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: Options(93181, PropLoot.None)));
        Assert.Equal((1u, 0u), (FakeBuildTable.LastPlaceLoot, FakeBuildTable.LastPlaceLootNode));
        kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: Options(93181, PropLoot.Fresh, 0x26ad4)));
        Assert.Equal((2u, 0x26ad4u), (FakeBuildTable.LastPlaceLoot, FakeBuildTable.LastPlaceLootNode));
    }

    [Fact]
    public void A_node_without_fresh_or_an_unknown_choice_places_nothing()
    {
        using var kiln = Start();
        var before = FakeBuildTable.LastPlaced;
        kiln.Run(() => Assert.Throws<ArgumentException>(() => Build.PlaceProp(Guid.NewGuid(), At, options: Options(93182, PropLoot.None, 5))));
        kiln.Run(() => Assert.Throws<ArgumentOutOfRangeException>(() => Build.PlaceProp(Guid.NewGuid(), At, options: Options(93182, (PropLoot)3))));
        Assert.Equal(before, FakeBuildTable.LastPlaced);
        Assert.Empty(Build.History("player:93182"));
    }

    [Fact]
    public void LootOf_reads_the_node_the_game_would_use_and_whether_it_rolled()
    {
        using var kiln = Start();
        var chest = new EntityId(700);
        kiln.Run(() => Assert.Null(Build.LootOf(chest)));
        Container(chest, version: 1, node: 0);
        var spent = kiln.Run(() => Build.LootOf(chest))!.Value;
        Assert.Equal((0u, true, "no loot"), (spent.Node, spent.Rolled, spent.DisplayName));
        Container(chest, version: 0, node: 7);
        var fresh = kiln.Run(() => Build.LootOf(chest))!.Value;
        Assert.Equal((7u, false, "loot not rolled yet"), (fresh.Node, fresh.Rolled, fresh.DisplayName));
        Container(chest, version: 3, node: 7, sceneNode: 9);  // a chest of the world: its own node is the one used
        var world = kiln.Run(() => Build.LootOf(chest))!.Value;
        Assert.Equal((9u, true, "loot rolled"), (world.Node, world.Rolled, world.DisplayName));
        kiln.Run(() => Assert.Null(Build.LootOf(EntityId.None)));
    }

    // A chest that has rolled gives nothing more after an undo; one nobody has opened still rolls, from the same node.
    [Theory]
    [InlineData(3u, 7u, null, 1u, 0u)]
    [InlineData(0u, 7u, null, 2u, 7u)]
    [InlineData(0u, 0u, 9u, 2u, 9u)]   // a chest of the world: the new one has no SceneLootNodeId
    public async Task A_chest_keeps_its_loot_state_through_undo_and_redo(uint version, uint node, uint? sceneNode, uint loot, uint from)
    {
        using var kiln = Start();
        const string owner = "player:93184";
        var chest = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));
        Container(chest, version, node, sceneNode);
        Assert.True(kiln.Run(() => Build.RemoveProp(chest, Options(93184))));
        await kiln.Run(() => Build.Undo(owner));
        Assert.Equal((loot, from), (FakeBuildTable.LastPlaceLoot, FakeBuildTable.LastPlaceLootNode));

        // the redo removes the new one, and the next undo puts it back with what that one had
        Container(FakeBuildTable.LastPlaced, version: loot == 1 ? 1u : 0u, node: from);
        await kiln.Run(() => Build.Redo(owner));
        await kiln.Run(() => Build.Undo(owner));
        Assert.Equal((loot, from), (FakeBuildTable.LastPlaceLoot, FakeBuildTable.LastPlaceLootNode));
    }

    [Fact]
    public async Task A_group_carries_the_choice_and_an_undo_of_it_keeps_the_loot_state()
    {
        using var kiln = Start();
        var chest = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));
        Container(chest, version: 1, node: 7);
        kiln.Run(() =>
        {
            using var group = Build.BeginTransaction(Options(93185, PropLoot.Fresh, 0x26ad4));
            Build.PlaceProp(Guid.NewGuid(), At, options: group.Options);
            Assert.Equal((2u, 0x26ad4u), (FakeBuildTable.LastPlaceLoot, FakeBuildTable.LastPlaceLootNode));
            Assert.True(Build.RemoveProp(chest, group.Options));
        });
        await kiln.Run(() => Build.Undo("player:93185"));
        Assert.Equal((1u, 0u), (FakeBuildTable.LastPlaceLoot, FakeBuildTable.LastPlaceLootNode));
    }

    // A game build that takes no loot choice must not keep the chest itself from coming back.
    [Fact]
    public async Task Where_no_choice_can_be_made_a_placement_says_so_and_an_undo_still_puts_the_chest_back()
    {
        using var kiln = Start();
        var chest = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));
        Container(chest, version: 1, node: 0);
        Assert.True(kiln.Run(() => Build.RemoveProp(chest, Options(93186))));
        FakeBuildTable.NoLootChoice = true;
        var no = kiln.Run(() => Assert.Throws<BuildException>(() => Build.PlaceProp(Guid.NewGuid(), At, options: Options(93187, PropLoot.None))));
        Assert.Contains("BuildOptions.Loot", no.Message);
        var before = FakeBuildTable.LastPlaced;
        var undo = (await kiln.Run(() => Build.Undo("player:93186")))!;
        Assert.NotEqual(before, FakeBuildTable.LastPlaced);
        Assert.Equal((false, 1), (undo.Complete, undo.PropsRestored));
        Assert.Contains("template's own loot", undo.Reason);
    }

    [Fact]
    public async Task An_emptied_chest_comes_back_emptied_and_any_other_as_its_template()
    {
        using var kiln = Start();
        const string owner = "player:93183";
        var emptied = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false, Loot = PropLoot.None }));
        var plain = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), At, options: new BuildOptions { Journal = false }));
        Container(emptied, version: 1, node: 0);
        Container(plain, version: 0, node: 0);

        Assert.True(kiln.Run(() => Build.RemoveProp(emptied, Options(93183))));
        await kiln.Run(() => Build.Undo(owner));
        Assert.Equal(1u, FakeBuildTable.LastPlaceLoot);

        Assert.True(kiln.Run(() => Build.RemoveProp(plain, Options(93183))));
        await kiln.Run(() => Build.Undo(owner));
        Assert.Equal(0u, FakeBuildTable.LastPlaceLoot);
    }
}

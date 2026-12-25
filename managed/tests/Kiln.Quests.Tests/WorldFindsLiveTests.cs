// SPDX-License-Identifier: MIT
// The live state of WorldFinds (Entity, Opened, Looted, Toggled) over the test kit's fake world: read for the placements whose
// area is loaded, on the tick thread only, and gone again with the entity.
using Kiln.TestKit;
using Xunit;

namespace Kiln.QuestTests;

// the kit is one server for the process: nothing else of this project runs beside it
[CollectionDefinition("Kiln harness", DisableParallelization = true)]
public sealed class HarnessCollection;

[Collection("Kiln harness")]
public sealed class WorldFindsLiveTests : IDisposable
{
    private static readonly WorldBox Everything = new(0, 0, 1024, 1024);

    public void Dispose() => WorldIndex.Reset();

    private static readonly string NotLoaded = $"{EntityId.None} opened= looted= toggled=";
    private static string State(WorldFind f) => $"{f.Entity} opened={f.Opened} looted={f.Looted} toggled={f.Toggled}";

    private static EntityId Place(KilnHarness kiln, Guid template, WorldPosition at)
    {
        var spawned = kiln.Run(() => Spawn.Entity(template, at));
        for (var i = 0; i < 10 && !spawned.IsCompleted; i++) kiln.Step();
        Assert.True(spawned.IsCompleted);
        return spawned.GetAwaiter().GetResult();
    }

    [Fact]
    public void Live_state_is_that_of_the_loaded_ones_and_only_on_the_tick_thread()
    {
        using var kiln = new KilnHarness();
        kiln.Step(2);
        var world = WorldFindsTests.SetupFindsWorld();
        Assert.True(WorldFinds.WhenReady(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult());
        kiln.Spawned.AddTemplate("LootChest_Random_shell", TemplateKind.Prop, id: world.PearlClam);
        kiln.Spawned.AddTemplate("Door_Secret_Stone01", TemplateKind.Prop, id: world.SecretDoor);

        // the near clam's area is loaded (the game settled it half a metre off), the far one's is not; a door stands at the near
        // place, and a door somebody built three metres beside the far place is not the placed one
        var clam = Place(kiln, world.PearlClam, new(60.5, 5, 55));
        kiln.Entities.SetBytes(clam, "RandomLootContainer", BitConverter.GetBytes(0u)).SetBytes(clam, "InventoryEmptyState", new byte[4]);
        var door = Place(kiln, world.SecretDoor, new(90, 15, 70));
        kiln.Entities.SetBytes(door, "ServerToggleState", new byte[1]);
        Place(kiln, world.SecretDoor, new(323, 8, 330));

        var clams = kiln.Run(() => WorldFinds.Near(new(60, 5, 55), 500, WorldFindKind.PearlClams));
        Assert.Equal([$"{clam} opened=False looted=False toggled=", NotLoaded], clams.Select(State));
        var doors = kiln.Run(() => WorldFinds.Near(new(90, 15, 70), 500, WorldFindKind.SecretDoors));
        Assert.Equal([$"{door} opened=False looted= toggled=False", NotLoaded], doors.Select(State));

        // a player opens the clam, takes the pearl, and opens the door
        kiln.Entities.SetBytes(clam, "RandomLootContainer", BitConverter.GetBytes(3u));
        Assert.Equal($"{clam} opened=True looted=False toggled=", State(kiln.Run(() => WorldFinds.RefreshState(clams[0]))));
        kiln.Entities.SetBytes(clam, "InventoryEmptyState", [0, 1, 0, 0]).SetBytes(door, "ServerToggleState", [1]);
        Assert.Equal($"{clam} opened=True looted=True toggled=", State(kiln.Run(() => WorldFinds.RefreshState(clams[0]))));
        Assert.Equal($"{door} opened=True looted= toggled=True", State(kiln.Run(() => WorldFinds.RefreshState(doors[0]))));

        // the area unloads: the placement stays, its state is unknown again
        kiln.Entities.Destroy(clam);
        var gone = kiln.Run(() => WorldFinds.RefreshState(clams[0]));
        Assert.Equal(NotLoaded, State(gone));
        Assert.Equal(clams[0].Position, gone.Position);

        // off the tick thread the places are answered without state; asking for the state itself says why not
        Assert.All(WorldFinds.InBox(Everything, WorldFindKind.SecretDoors), d => Assert.False(d.Loaded));
        Assert.All(kiln.Run(() => WorldFinds.InBox(Everything, WorldFindKind.SecretDoors, includeState: false)), d => Assert.False(d.Loaded));
        Assert.Throws<InvalidOperationException>(() => WorldFinds.RefreshState(doors[0]));
    }
}

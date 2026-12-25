// SPDX-License-Identifier: MIT
// The live state of WorldFinds (Entity, Opened, Looted, Toggled) over the test kit's fake world: read for the placements whose
// area is loaded, on the tick thread only, and gone again with the entity.
using Kiln.TestKit;
using Xunit;

namespace Kiln.WorldTests;

[Collection("kiln.world backend")]
public sealed class WorldFindsLiveTests : IDisposable
{
    // The shipped world as the index reads it: two pearl clams and two secret doors, one of each near and one far away.
    private sealed class ShippedWorld : IWorldData
    {
        public readonly Guid PearlClam = Guid.NewGuid(), SecretDoor = Guid.NewGuid();

        public string Route => "fake";
        public List<QueryRecord> Queries() => [];
        public WorldIndex.SceneInfo? Scene() => new(Guid.Empty, 4, 16, "fake");
        public IEnumerable<Guid> Templates() => [PearlClam, SecretDoor];

        public TemplateData? Template(Guid g) =>
            g == PearlClam ? new(g, "LootChest_Random_shell", [Fnv.Component("RandomLootContainer"), Fnv.Component("InventoryEmptyState")], [], 0, 0, null, false)
            : g == SecretDoor ? new(g, "Door_Secret_Stone01", [Fnv.Component("InteractionToggle"), Fnv.Component("ServerToggleState")], [], 0, 0, null, false)
            : null;

        public (Guid[] Templates, List<ScenePlacement> Placements) Chunk(WorldIndex.SceneInfo scene, int part, bool all, Func<Guid, bool>? want, bool withLoot) =>
            part switch
            {
                0 => ([PearlClam, SecretDoor], [new(0, 0, PearlClam, new(60, 5, 55), [], null, 0), new(0, 1, SecretDoor, new(90, 15, 70), [], null, 0)]),
                5 => ([PearlClam, SecretDoor], [new(5, 0, PearlClam, new(300, 4, 310), [], null, 0), new(5, 1, SecretDoor, new(320, 8, 330), [], null, 0)]),
                _ => ([], []),
            };
    }

    private sealed class NoResources : IGameResources
    {
        public bool Available => true;
        public AssetKey[] List(uint type) => [];
        public byte[]? Read(AssetKey key) => null;
    }

    // The kit's type table turns rows on that stay on in this process: the next class starts from none again.
    public void Dispose()
    {
        WorldIndex.Reset();
        WorldNative.Reset();
        WorldWrites.Reset();
        WorldCapabilities.Reset();
        Capabilities.Reset();
    }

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
        WorldIndex.Reset();
        var world = new ShippedWorld();
        WorldIndex.Source = new NoResources();
        WorldIndex.Data = world;
        Assert.True(WorldIndex.Wait(bosses: true, TimeSpan.FromSeconds(30)));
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

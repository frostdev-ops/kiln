// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.BlockTests;

/// <summary>The creature points of a graph Kiln's table doesn't have (a copy of one of the game's) are read from the graph.</summary>
[Collection("CreatureRigSlots")]
public sealed class CreatureRigSlotTests : IDisposable
{
    private static readonly Guid Wolf = new("3180813f-a50d-47fc-be92-29a2383bd47d");
    private readonly Func<Guid, (CreatureRigSlots.Graph? Graph, string Why)> _read = CreatureRigSlots.Read;
    private readonly Func<Slot, uint?> _slot = CreatureRigSlots.GameSlot;
    private readonly Func<long> _session = CreatureRigSlots.Session;
    private readonly Action<string> _say = CreatureRigSlots.Say;
    private readonly Func<Guid, nuint> _served = CreatureRigSlots.Served;
    private readonly List<Guid> _asked = [];
    private readonly List<string> _said = [];
    private CreatureRigSlots.Graph? _graph;
    private long _world = 1;
    private nuint _copy = 0x1000;

    public CreatureRigSlotTests()
    {
        CreatureRigSlots.Reset();
        CreatureRigSlots.Read = g =>
        {
            _asked.Add(g);
            return _graph is { } found ? (found, "") : (null, "there is no such resource");
        };
        // the game numbers its slots otherwise than Kiln
        CreatureRigSlots.GameSlot = s => s switch
        {
            Slot.Root => 0u, Slot.Head => 5u, Slot.Chest => 6u, Slot.HandR => 7u, _ => null,
        };
        CreatureRigSlots.Session = () => _world;
        CreatureRigSlots.Say = _said.Add;
        CreatureRigSlots.Served = _ => _copy;
    }

    public void Dispose()
    {
        CreatureRigSlots.Read = _read;
        CreatureRigSlots.GameSlot = _slot;
        CreatureRigSlots.Session = _session;
        CreatureRigSlots.Say = _say;
        CreatureRigSlots.Served = _served;
        CreatureRigSlots.Reset();
    }

    private static CreatureRigSlots.Graph Rig(int jointCount, params (int Bit, long Joint)[] mapped)
    {
        var joints = new long[36];
        foreach (var (bit, joint) in mapped) joints[bit] = joint;
        return new(joints, jointCount);
    }

    private static string[] Sorted(IReadOnlyList<string> names) => names.Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void ACopyHasThePointsItsOwnGraphMaps()
    {
        var copy = Guid.NewGuid();
        _graph = Rig(96, (5, 17), (6, 15));  // the right hand stays on the root joint: not a point of its own
        Assert.Equal(["Chest", "Head", "Root"], Sorted(CreatureVisuals.Names(copy, ulong.MaxValue, null)));
        Assert.Equal(["Head"], CreatureVisuals.Names(copy, 1UL << (int)Slot.Head, null));
        Assert.Equal([copy], _asked);  // once
        Assert.Empty(_said);
    }

    [Fact]
    public void TheGamesGraphsComeFromTheTableWithoutARead()
    {
        Assert.Contains("Chest", CreatureVisuals.Names(Wolf, ulong.MaxValue, null));
        Assert.Empty(CreatureVisuals.Names(Guid.Empty, ulong.MaxValue, null));
        Assert.Empty(_asked);
    }

    [Fact]
    public void AGraphThatCannotBeReadIsNamedOnceAndAskedForAgain()
    {
        var copy = Guid.NewGuid();
        Assert.Empty(CreatureVisuals.Names(copy, ulong.MaxValue, null));
        Assert.Empty(CreatureVisuals.Names(copy, ulong.MaxValue, null));
        var line = Assert.Single(_said);
        Assert.Contains(copy.ToString("D"), line);
        Assert.Contains("there is no such resource", line);
        _graph = Rig(96, (5, 17));
        Assert.Equal(["Head", "Root"], Sorted(CreatureVisuals.Names(copy, ulong.MaxValue, null)));
    }

    [Fact]
    public void AGraphWhoseSlotTableDoesNotFitHasNoPoints()
    {
        var past = Guid.NewGuid();
        _graph = Rig(10, (5, 17));  // joint 17 of a skeleton of 10
        Assert.Empty(CreatureVisuals.Names(past, ulong.MaxValue, null));
        Assert.Empty(CreatureVisuals.Names(past, ulong.MaxValue, null));
        Assert.Single(_asked);
        Assert.Single(_said);
        _graph = new(new long[35], 96);
        Assert.Empty(CreatureVisuals.Names(Guid.NewGuid(), ulong.MaxValue, null));
        Assert.Equal(2, _said.Count);
        _graph = Rig(0, (5, 17));  // the skeleton was not read: the table stands
        Assert.Equal(["Head", "Root"], Sorted(CreatureVisuals.Names(Guid.NewGuid(), ulong.MaxValue, null)));
    }

    [Fact]
    public void AGraphThatDoesNotDecodeIsNotReadOnEveryCall()
    {
        var bad = Guid.NewGuid();
        _graph = new([], 0, "its bytes end too soon");
        Assert.Empty(CreatureVisuals.Names(bad, ulong.MaxValue, null));
        Assert.Empty(CreatureVisuals.Names(bad, ulong.MaxValue, null));
        Assert.Single(_asked);
        Assert.Contains("its bytes end too soon", Assert.Single(_said));
    }

    [Fact]
    public void ANewWorldReadsAgain()
    {
        var copy = Guid.NewGuid();
        _graph = Rig(96, (5, 17));
        Assert.Equal(["Head", "Root"], Sorted(CreatureVisuals.Names(copy, ulong.MaxValue, null)));
        _graph = Rig(96, (6, 15));
        _world = 2;
        Assert.Equal(["Chest", "Root"], Sorted(CreatureVisuals.Names(copy, ulong.MaxValue, null)));
        Assert.Equal(2, _asked.Count);
    }

    [Fact]
    public void ACopyRegisteredAgainWithOtherJointsIsReadAgain()
    {
        var copy = Guid.NewGuid();
        _graph = Rig(96, (5, 17));
        Assert.Equal(["Head", "Root"], Sorted(CreatureVisuals.Names(copy, ulong.MaxValue, null)));
        (_graph, _copy) = (Rig(96, (6, 15)), 0x2000);  // its mod was reloaded with a changed graph
        Assert.Equal(["Chest", "Root"], Sorted(CreatureVisuals.Names(copy, ulong.MaxValue, null)));
        Assert.Equal(["Chest", "Root"], Sorted(CreatureVisuals.Names(copy, ulong.MaxValue, null)));
        Assert.Equal(2, _asked.Count);
        // its mod is gone: a creature in the world keeps the graph it was loaded with
        (_graph, _copy) = (null, 0);
        Assert.Equal(["Chest", "Root"], Sorted(CreatureVisuals.Names(copy, ulong.MaxValue, null)));
        Assert.Equal(2, _asked.Count);
        Assert.Empty(_said);
    }

    [Fact]
    public void AGraphThatDidNotDecodeIsReadAgainOnceItIsRepaired()
    {
        var copy = Guid.NewGuid();
        _graph = new([], 0, "its bytes end too soon");
        Assert.Empty(CreatureVisuals.Names(copy, ulong.MaxValue, null));
        (_graph, _copy) = (Rig(96, (5, 17)), 0x2000);
        Assert.Equal(["Head", "Root"], Sorted(CreatureVisuals.Names(copy, ulong.MaxValue, null)));
        Assert.Single(_said);
    }
}

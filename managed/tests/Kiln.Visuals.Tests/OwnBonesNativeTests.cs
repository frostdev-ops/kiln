// SPDX-License-Identifier: MIT
// OwnBonesNative against a fake kiln.internal.own_bones table: the layouts of kiln_own_bones.h, which files and rows reach
// native, and what a refused file takes with it.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed unsafe class OwnBonesNativeTests : IDisposable
{
    // what the fake native side was given: per call, the file numbers, or the rows
    private static readonly List<uint[]> SetCalls = [], ClipCalls = [];
    private static readonly List<string> Names = [];
    private static readonly List<OwnBonesNative.ClipRow> Clips = [];
    private static readonly List<OwnBonesNative.TurnRow> Turns = [];
    private static ushort[] _parents = [];
    private static uint _entity, _playing, _turning;

    private readonly OwnBonesNative.Table* _table;
    private readonly FakeBoneHost _host = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("kiln-own-bones").FullName;

    public OwnBonesNativeTests()
    {
        BoneRuntime.Reset(_host);
        SetCalls.Clear();
        Names.Clear();
        ClipCalls.Clear();
        Clips.Clear();
        Turns.Clear();
        _parents = [];
        _entity = _playing = _turning = 0;
        _table = (OwnBonesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(OwnBonesNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(OwnBonesNative.Table), Version = OwnBonesNative.Version };
        _table->SetSets = &SetSets;
        _table->SetClips = &SetClips;
        _table->SetPlayerSkeleton = &SetSkeleton;
        _table->SetPlaying = &SetPlaying;
        _table->SetTurns = &SetTurns;
        _table->Drawn = &DrawnOf;
    }

    public void Dispose()
    {
        BoneRuntime.Reset();
        NativeMemory.Free(_table);
        Directory.Delete(_folder, recursive: true);
    }

    // a file whose first byte is 'X' is refused, as native refuses a list holding one broken file
    private static int Take(List<uint[]> calls, OwnBonesNative.FileRow* files, uint count, uint rowSize)
    {
        var numbers = new uint[count];
        var broken = false;
        for (var i = 0; i < count; i++)
        {
            var f = (OwnBonesNative.FileRow*)((byte*)files + i * rowSize);
            numbers[i] = f->Number;
            Names.Add(System.Text.Encoding.UTF8.GetString(f->Name, (int)f->NameLength));
            broken |= f->Size == 0 || f->Bytes[0] == (byte)'X';
        }
        calls.Add(numbers);
        return broken ? -1 : OwnBonesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetSets(ulong owner, OwnBonesNative.FileRow* files, uint count, uint rowSize) => Take(SetCalls, files, count, rowSize);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetClips(ulong owner, OwnBonesNative.FileRow* files, uint count, uint rowSize) => Take(ClipCalls, files, count, rowSize);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetSkeleton(ulong owner, ushort* parents, uint count)
    {
        _parents = new Span<ushort>(parents, (int)count).ToArray();
        return OwnBonesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPlaying(ulong owner, uint entity, OwnBonesNative.ClipRow* rows, uint count, uint rowSize)
    {
        _playing = entity;
        Clips.Clear();
        for (var i = 0; i < count; i++) Clips.Add(*(OwnBonesNative.ClipRow*)((byte*)rows + i * rowSize));
        return Clips.Any(r => float.IsInfinity(r.Speed)) ? 1 : OwnBonesNative.Ok;  // KILN_ERR_INVALID_ARGUMENT
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetTurns(ulong owner, uint entity, OwnBonesNative.TurnRow* rows, uint count, uint rowSize)
    {
        _turning = entity;
        Turns.Clear();
        for (var i = 0; i < count; i++) Turns.Add(*(OwnBonesNative.TurnRow*)((byte*)rows + i * rowSize));
        return Turns.Any(r => r.Offset.X > 1000) ? 1 : OwnBonesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DrawnOf(uint entity, uint set, uint joint, OwnBonesNative.DrawnRow* row)
    {
        if (row->Size != sizeof(OwnBonesNative.DrawnRow) || joint != 103) return -1;
        _entity = entity;
        row->X = 1000.5;
        row->Y = set;
        row->Z = -2;
        row->Rotation = new Quaternion(0, 0, 0, 1);
        row->LocalPosition = new Vector3(1, 2, 3);
        row->LocalRotation = new Quaternion(1, 0, 0, 0);
        row->LocalScale = new Vector3(4, 5, 6);
        return OwnBonesNative.Ok;
    }

    private string File(string name, string content)
    {
        var path = Path.Combine(_folder, name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void LayoutsAreTheAbis()
    {
        Assert.Equal(32, sizeof(OwnBonesNative.FileRow));
        Assert.Equal(16, (int)Marshal.OffsetOf<OwnBonesNative.FileRow>(nameof(OwnBonesNative.FileRow.Name)));
        Assert.Equal(48, sizeof(OwnBonesNative.ClipRow));
        Assert.Equal(56, sizeof(OwnBonesNative.TurnRow));
        Assert.Equal(88, sizeof(OwnBonesNative.DrawnRow));
        Assert.Equal(72, sizeof(OwnBonesNative.Table));
        Assert.Equal(32, (int)Marshal.OffsetOf<OwnBonesNative.ClipRow>(nameof(OwnBonesNative.ClipRow.StartMs)));
        Assert.Equal(16, (int)Marshal.OffsetOf<OwnBonesNative.TurnRow>(nameof(OwnBonesNative.TurnRow.Turn)));
        Assert.Equal(48, (int)Marshal.OffsetOf<OwnBonesNative.DrawnRow>(nameof(OwnBonesNative.DrawnRow.LocalPosition)));
    }

    [Fact]
    public void OneBrokenFileDoesNotTakeTheOthersWithIt()
    {
        var sink = new OwnBonesNative(_table);
        sink.Sets([new(1, File("a", "good")), new(2, File("b", "X broken")), new(3, Path.Combine(_folder, "missing")),
            new(4, File("c", "good too"))]);
        // the whole list, each alone, then the good ones
        Assert.Equal([[1u, 2u, 4u], [1u], [2u], [4u], [1u, 4u]], SetCalls);
        Assert.Equal(["a", "b", "c"], Names.Distinct());  // no set of the catalog: named after the file, for native's log
        sink.Sets([]);
        Assert.Empty(SetCalls[^1]);
    }

    [Fact]
    public void ClipsOfThePlayersBonesOnlyStayAway()
    {
        var sink = new OwnBonesNative(_table);
        sink.Clips([new(7, 1, File("own", "clip")), new(8, 0, File("player", "clip"))]);
        Assert.Equal([[7u]], ClipCalls);
    }

    [Fact]
    public void RowsReachNativeAsGiven()
    {
        var sink = new OwnBonesNative(_table);
        sink.Playing(5, [new(7, 2, 0.5f, 1.5f, float.NaN, 0.1f, 0.2f, 1000, 2000)]);
        var c = Assert.Single(Clips);
        Assert.Equal((5u, 7u, 2, 0.5f, 1.5f, 0.1f, 0.2f, 0u, 1000L, 2000L),
            (_playing, c.Clip, c.Order, c.Weight, c.Speed, c.FadeIn, c.FadeOut, c.Reserved, c.StartMs, c.EndMs));
        Assert.True(float.IsNaN(c.Place));

        var turn = new Quaternion(0, 0, 0.6f, 0.8f);
        sink.Turns(5, [new(0, 3, 1, 0, 1, turn, default, Vector3.One), new(1, 102, 9, 4, 0.25f, turn, new(1, 2, 3), new(2, 2, 2))]);
        var t = Assert.Single(Turns);  // set 0 is the player's own bone: not this sink's
        Assert.Equal((5u, 1u, (ushort)102, (ushort)9, 4, 0.25f, turn, new Vector3(1, 2, 3), new Vector3(2, 2, 2)),
            (_turning, t.Set, t.Joint, t.Flags, t.Order, t.Weight, t.Turn, t.Offset, t.Scale));

        // however many there are
        sink.Playing(5, [.. Enumerable.Range(0, 3000).Select(i => new BoneClipRow((uint)i + 1, i, 1, 1, float.NaN, 0, 0, 0, 0))]);
        Assert.Equal(3000, Clips.Count);
        sink.Turns(5, [.. Enumerable.Range(0, 3000).Select(i => new BoneTurnRow(1, 102, 1, i, 1, turn, default, Vector3.One))]);
        Assert.Equal(3000, Turns.Count);
        Assert.Empty(_host.Logs);
    }

    [Fact]
    public void AListNativeRefusesIsSaidOnce()
    {
        var sink = new OwnBonesNative(_table);
        for (var i = 0; i < 2; i++)
        {
            sink.Playing(5, [new(7, 2, 1, float.PositiveInfinity, float.NaN, 0, 0, 0, 0)]);
            sink.Turns(5, [new(9, 102, 2, 0, 1, Quaternion.Identity, new(5000, 0, 0), Vector3.One)]);
        }
        Assert.Collection(_host.Logs,
            l => Assert.Contains("the clips of character 5 are not drawn, a number in them can't be used: number 7", l),
            l => Assert.Contains("the turned bones of character 5 are not drawn, a number in them can't be used: number 9 bone 102", l));
    }

    [Fact]
    public void WhereABoneIs()
    {
        var sink = new OwnBonesNative(_table);
        Assert.False(sink.Drawn(5, 0, 103, out _));  // the player's bones are the other sink's
        Assert.False(sink.Drawn(5, 9, 104, out _));
        Assert.True(sink.Drawn(5, 9, 103, out var bone));
        Assert.Equal(5u, _entity);
        Assert.Equal(new WorldPosition(1000.5, 9, -2), bone.Position);
        Assert.Equal((new Vector3(1, 2, 3), new Quaternion(1, 0, 0, 0), new Vector3(4, 5, 6)),
            (bone.LocalPosition, bone.LocalRotation, bone.LocalScale));
    }

    [Fact]
    public void ThePlayerSkeletonsRootHasNoParent()
    {
        var sink = new OwnBonesNative(_table);
        var joints = Enumerable.Range(-1, 102).Select(i => (long)i).ToList();
        joints[50] = 65535;
        sink.SendSkeleton(joints);
        Assert.Equal(102, _parents.Length);
        Assert.Equal((ushort.MaxValue, (ushort)0, ushort.MaxValue, (ushort)100), (_parents[0], _parents[1], _parents[50], _parents[101]));
        _parents = [];
        sink.SendSkeleton(joints.Take(101).ToList());
        Assert.Empty(_parents);
    }
}

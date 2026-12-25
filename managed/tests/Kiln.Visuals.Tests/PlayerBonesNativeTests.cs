// SPDX-License-Identifier: MIT
// PlayerBonesNative against a fake kiln.internal.bone_layer table: the layouts of kiln_bone_layer.h, and which files and
// rows reach native.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace VisualsTests;

public sealed unsafe class PlayerBonesNativeTests : IDisposable
{
    // what the fake native side was given
    private static readonly List<(uint Clip, uint Set, string Bytes)[]> ClipCalls = [];
    private static readonly List<PlayerBonesNative.ClipRow> Playing = [];
    private static readonly List<PlayerBonesNative.TurnRow> Turns = [];
    private static readonly List<PlayerBonesNative.SizeRow> Sizes = [];
    private static uint _entity;

    private readonly PlayerBonesNative.Table* _table;
    private readonly string _folder = Directory.CreateTempSubdirectory("kiln-player-bones").FullName;

    public PlayerBonesNativeTests()
    {
        ClipCalls.Clear();
        Playing.Clear();
        Turns.Clear();
        Sizes.Clear();
        _entity = 0;
        _table = (PlayerBonesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(PlayerBonesNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(PlayerBonesNative.Table), Version = PlayerBonesNative.Version };
        _table->Clips = &SetClips;
        _table->Playing = &SetPlaying;
        _table->Turns = &SetTurns;
        _table->Drawn = &DrawnOf;
        _table->Proportions = &SetSizes;
    }

    public void Dispose()
    {
        NativeMemory.Free(_table);
        Directory.Delete(_folder, recursive: true);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetClips(ulong owner, PlayerBonesNative.FileRow* files, uint count, uint rowSize)
    {
        var given = new (uint, uint, string)[count];
        for (var i = 0; i < count; i++)
        {
            var f = (PlayerBonesNative.FileRow*)((byte*)files + i * rowSize);
            given[i] = (f->Clip, f->Set, System.Text.Encoding.UTF8.GetString(f->Bytes, (int)f->Size));
        }
        ClipCalls.Add(given);
        return PlayerBonesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPlaying(ulong owner, uint entity, PlayerBonesNative.ClipRow* rows, uint count, uint rowSize)
    {
        _entity = entity;
        Playing.Clear();
        for (var i = 0; i < count; i++) Playing.Add(*(PlayerBonesNative.ClipRow*)((byte*)rows + i * rowSize));
        return PlayerBonesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetTurns(ulong owner, uint entity, PlayerBonesNative.TurnRow* rows, uint count, uint rowSize)
    {
        _entity = entity;
        Turns.Clear();
        for (var i = 0; i < count; i++) Turns.Add(*(PlayerBonesNative.TurnRow*)((byte*)rows + i * rowSize));
        return PlayerBonesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetSizes(ulong owner, uint entity, PlayerBonesNative.SizeRow* rows, uint count, uint rowSize)
    {
        _entity = entity;
        Sizes.Clear();
        for (var i = 0; i < count; i++) Sizes.Add(*(PlayerBonesNative.SizeRow*)((byte*)rows + i * rowSize));
        return PlayerBonesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DrawnOf(uint entity, uint joint, PlayerBonesNative.DrawnRow* row)
    {
        if (joint != 20) return -1;
        row->X = 1000.5;
        row->Y = entity;
        row->Z = -2;
        row->Rotation = new Quaternion(0, 0, 0, 1);
        row->LocalPosition = new Vector3(1, 2, 3);
        row->LocalRotation = new Quaternion(1, 0, 0, 0);
        row->LocalScale = new Vector3(4, 5, 6);
        return PlayerBonesNative.Ok;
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
        Assert.Equal(24, sizeof(PlayerBonesNative.FileRow));
        Assert.Equal(48, sizeof(PlayerBonesNative.ClipRow));
        Assert.Equal(56, sizeof(PlayerBonesNative.TurnRow));
        Assert.Equal(12, sizeof(PlayerBonesNative.SizeRow));
        Assert.Equal(80, sizeof(PlayerBonesNative.DrawnRow));
        Assert.Equal(56, sizeof(PlayerBonesNative.Table));
        Assert.Equal(8, (int)Marshal.OffsetOf<PlayerBonesNative.FileRow>(nameof(PlayerBonesNative.FileRow.Bytes)));
        Assert.Equal(32, (int)Marshal.OffsetOf<PlayerBonesNative.ClipRow>(nameof(PlayerBonesNative.ClipRow.StartMs)));
        Assert.Equal(16, (int)Marshal.OffsetOf<PlayerBonesNative.TurnRow>(nameof(PlayerBonesNative.TurnRow.Turn)));
        Assert.Equal(24, (int)Marshal.OffsetOf<PlayerBonesNative.DrawnRow>(nameof(PlayerBonesNative.DrawnRow.Rotation)));
    }

    [Fact]
    public void ClipsOfEverySetReachNativeAndUnreadableOnesDoNot()
    {
        var sink = new PlayerBonesNative(_table);
        sink.Clips([new(7, 0, File("a", "one")), new(8, 3, File("b", "two")), new(9, 0, Path.Combine(_folder, "missing")),
            new(10, 0, File("c", "")), new(0, 0, File("d", "no number"))]);
        Assert.Equal([(7u, 0u, "one"), (8u, 3u, "two")], Assert.Single(ClipCalls));
        sink.Clips([]);
        Assert.Empty(ClipCalls[^1]);
    }

    [Fact]
    public void RowsReachNativeAsGiven()
    {
        var sink = new PlayerBonesNative(_table);
        sink.Playing(5, [new(7, 2, 0.5f, 1.5f, float.NaN, 0.1f, 0.2f, 1000, 2000)]);
        var c = Assert.Single(Playing);
        Assert.Equal((5u, 7u, 2, 0.5f, 1.5f, 0.1f, 0.2f, 0u, 1000L, 2000L),
            (_entity, c.Clip, c.Order, c.Weight, c.Speed, c.FadeIn, c.FadeOut, c.Reserved, c.StartMs, c.EndMs));
        Assert.True(float.IsNaN(c.Place));

        var turn = new Quaternion(0, 0, 0.6f, 0.8f);
        sink.Turns(6, [new(0, 20, 9, 4, 0.25f, turn, new(1, 2, 3), new(2, 2, 2)), new(1, 102, 1, 0, 1, turn, default, Vector3.One)]);
        var t = Assert.Single(Turns);  // another set is a mod's own bone: not this sink's
        Assert.Equal((6u, 0u, (ushort)20, (ushort)9, 4, 0.25f, turn, new Vector3(1, 2, 3), new Vector3(2, 2, 2)),
            (_entity, t.Set, t.Joint, t.Flags, t.Order, t.Weight, t.Turn, t.Offset, t.Scale));

        var many = Enumerable.Range(0, 40).Select(i => new BoneClipRow((uint)i + 1, 39 - i, 1, 1, float.NaN, 0, 0, 0, 0)).ToList();
        sink.Playing(5, many);
        Assert.Equal(32, Playing.Count);
        Assert.Equal(8, Playing.Min(r => r.Order));  // the highest orders are kept
    }

    [Fact]
    public void ProportionsReachNativeWithoutTheRowsItWouldRefuse()
    {
        var sink = new PlayerBonesNative(_table);
        sink.Proportions(5, [new(17, 1.2f, 1.1f), new(0, 2, 2), new(102, 2, 2), new(2, 0, 1), new(3, 1, float.NaN),
            new(101, 1, 0.5f)]);
        Assert.Equal(5u, _entity);
        Assert.Equal([((ushort)17, 1.2f, 1.1f), ((ushort)101, 1f, 0.5f)], Sizes.Select(r => (r.Joint, r.Length, r.Thickness)));
        sink.Proportions(5, []);
        Assert.Empty(Sizes);
    }

    [Fact]
    public void WhereABoneIs()
    {
        var sink = new PlayerBonesNative(_table);
        Assert.False(sink.Drawn(5, 9, 20, out _));  // a mod's own bones are the other sink's
        Assert.False(sink.Drawn(5, 0, 102, out _));
        Assert.False(sink.Drawn(5, 0, 21, out _));
        Assert.True(sink.Drawn(5, 0, 20, out var bone));
        Assert.Equal(new WorldPosition(1000.5, 5, -2), bone.Position);
        Assert.Equal((new Vector3(1, 2, 3), new Quaternion(1, 0, 0, 0), new Vector3(4, 5, 6)),
            (bone.LocalPosition, bone.LocalRotation, bone.LocalScale));
    }
}

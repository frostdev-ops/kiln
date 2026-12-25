// SPDX-License-Identifier: MIT
// Where a bone was drawn, as native hands it over: the bytes of native/services/visuals/tests/data/bone_drawn_rows.txt, which
// native's own test reads as its structs (bone_rows_test.cpp). The other way: BoneSeamTests.cs and bone_rows.txt.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace VisualsTests;

public sealed unsafe class BoneRowBytesTests
{
    private const string Rows = "native/services/visuals/tests/data/bone_drawn_rows.txt";
    private static readonly Dictionary<string, byte[]> Drawn = Read();
    private static readonly Quaternion Turn = new(0, 0, 0.6f, 0.8f);

    private static Dictionary<string, byte[]> Read([CallerFilePath] string self = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "../../.."));
        return File.ReadAllLines(Path.Combine(root, Rows)).Select(l => l.Split(' ')).ToDictionary(l => l[0], l => Convert.FromHexString(l[1]));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OwnDrawn(uint entity, uint set, uint joint, OwnBonesNative.DrawnRow* row) => Fill("own_drawn", row);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlayerDrawn(uint entity, uint joint, PlayerBonesNative.DrawnRow* row) => Fill("player_drawn", row);

    private static int Fill(string kind, void* row)
    {
        Drawn[kind].CopyTo(new Span<byte>(row, Drawn[kind].Length));
        return 0;
    }

    [Fact]
    public void WhereABoneIsIsReadAsNativeWritesIt()
    {
        Assert.Equal((sizeof(OwnBonesNative.DrawnRow), sizeof(PlayerBonesNative.DrawnRow)), (Drawn["own_drawn"].Length, Drawn["player_drawn"].Length));
        var own = (OwnBonesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(OwnBonesNative.Table));
        var player = (PlayerBonesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(PlayerBonesNative.Table));
        try
        {
            own->Header = new ServiceHeader { Size = (uint)sizeof(OwnBonesNative.Table), Version = OwnBonesNative.Version };
            own->Drawn = &OwnDrawn;
            player->Header = new ServiceHeader { Size = (uint)sizeof(PlayerBonesNative.Table), Version = PlayerBonesNative.Version };
            player->Drawn = &PlayerDrawn;
            BoneDrawnRow drawn = new(new WorldPosition(1000.5, 9, -2), Turn, new(1, 2, 3), new(0.6f, 0, 0, 0.8f), new(4, 5, 6));
            Assert.True(new OwnBonesNative(own).Drawn(5, 9, 103, out var a));
            Assert.True(new PlayerBonesNative(player).Drawn(5, 0, 40, out var b));
            Assert.Equal((drawn, drawn), (a, b));
        }
        finally
        {
            NativeMemory.Free(own);
            NativeMemory.Free(player);
        }
    }

    // bone_rows_test.cpp has the same numbers: a turn means the same on both sides, also two after another.
    [Fact]
    public void ATurnMeansTheSameOnBothSides()
    {
        var x = Vector3.Transform(Vector3.UnitX, Turn);
        Assert.Equal(0.28f, x.X, 5);
        Assert.Equal(0.96f, x.Y, 5);
        var both = Vector3.Transform(Vector3.UnitX, new Quaternion(0.6f, 0, 0, 0.8f) * Turn);
        Assert.Equal(0.28f, both.X, 5);
        Assert.Equal(0.2688f, both.Y, 5);
        Assert.Equal(0.9216f, both.Z, 5);
    }

    // The sinks hand a clip's times to native as they are. Native counts by the steady clock (kiln_own_bones.h,
    // kiln_bone_layer.h), which is the performance counter; Environment.TickCount64 runs apart from it and moves in steps.
    [Fact]
    public void TheClockIsTheOneNativeReads()
    {
        static long Now() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency;
        for (var i = 0; i < 40; i++)
        {
            var before = Now();
            Assert.InRange(BoneSync.LiveHost.Instance.NowMs, before, Now());
            Thread.Sleep(1);
        }
    }
}

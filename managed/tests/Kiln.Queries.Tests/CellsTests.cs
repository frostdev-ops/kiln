// SPDX-License-Identifier: MIT
// Queries.GroundHeight and Queries.ShapeCast (since 0.2.0-dev.33.28) over a made up kiln.queries.cells: what reaches the
// table and what comes back, the threads, and the mirror of the header's records.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace QueriesTests;

public sealed unsafe class CellsTests
{
    private static readonly WorldPosition A = new(1000, 40, 2000), B = new(1006, 40, 2000);

    private sealed class CellsBackend(IKilnBackend inner, nint table) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread => inner.IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint version) => name == QueriesNative.CellsService ? table : inner.Service(name, version);
    }

    private static QueriesNative.GroundRequest LastGround;
    private static QueriesNative.CastRequest LastCast;
    private static int Answer;                  // the table's return value
    private static string Refusal = "";         // with ok = 0, or the reason beside a wrong thread
    private static readonly Dictionary<string, nint> Texts = [];

    private static NativeStr Text(string s)
    {
        if (!Texts.TryGetValue(s, out var at)) Texts[s] = at = Marshal.StringToCoTaskMemUTF8(s);
        return new NativeStr { Ptr = (byte*)at, Len = (nuint)System.Text.Encoding.UTF8.GetByteCount(s) };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Ground(ulong owner, QueriesNative.GroundRequest* request, QueriesNative.GroundResult* result)
    {
        LastGround = *request;
        if (Refusal.Length > 0) result->Reason = Text(Refusal);
        else
        {
            result->Ok = result->Found = 1;
            result->Y = request->From.Y - 1.25;
            result->Voxel = 0xFFC8;
        }
        return Answer;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Cast(ulong owner, QueriesNative.CastRequest* request, QueriesNative.CastResult* result)
    {
        LastCast = *request;
        result->Length = 6;
        result->Distance = 2.5;
        result->Stop = new(new WorldPosition(request->From.X + 2.5, request->From.Y, request->From.Z));
        if (Refusal.Length > 0) result->Reason = Text(Refusal);
        else result->Ok = result->Hit = 1;
        return Answer;
    }

    private static void WithTable(Action<KilnHarness> test)
    {
        using var kiln = new KilnHarness();
        kiln.Step(2);
        var table = new QueriesNative.CellsTable
        {
            Header = new ServiceHeader { Size = (uint)sizeof(QueriesNative.CellsTable), Version = QueriesNative.Version },
            Ground = &Ground,
            Cast = &Cast,
        };
        var previous = Backend.Current;
        try
        {
            Backend.Current = new CellsBackend(previous, (nint)(&table));
            QueriesNative.Forget();
            (Answer, Refusal) = (QueriesNative.Ok, "");
            kiln.Run(() => Capabilities.Report(QueriesCaps.Cells, CapabilityState.Available));
            test(kiln);
        }
        finally { Backend.Current = previous; QueriesNative.Forget(); }
    }

    private static QueriesNative.BoxRequest LastBox;
    private static int Boxes;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int BoxCells(ulong owner, QueriesNative.BoxRequest* request, ushort* cells, uint capacity, QueriesNative.BoxResult* result)
    {
        LastBox = *request;
        Boxes++;
        if (Refusal.Length > 0) result->Reason = Text(Refusal);
        else
        {
            result->Ok = 1;
            result->Cell = 0.5;
            result->Origin = new(new WorldPosition(1000, 40, 2000));
            for (uint i = 0; i < capacity; i++) cells[i] = (ushort)i;
        }
        return Answer;
    }

    // the table of 1.0, with its third entry
    private static void WithBoxTable(Action<KilnHarness> test)
    {
        using var kiln = new KilnHarness();
        kiln.Step(2);
        var table = new QueriesNative.CellsTableWithBox
        {
            Base = new QueriesNative.CellsTable
            {
                Header = new ServiceHeader { Size = (uint)sizeof(QueriesNative.CellsTableWithBox), Version = QueriesNative.Version },
                Ground = &Ground,
                Cast = &Cast,
            },
            Box = &BoxCells,
        };
        var previous = Backend.Current;
        try
        {
            Backend.Current = new CellsBackend(previous, (nint)(&table));
            QueriesNative.Forget();
            (Answer, Refusal, Boxes) = (QueriesNative.Ok, "", 0);
            kiln.Run(() => Capabilities.Report(QueriesCaps.Cells, CapabilityState.Available));
            test(kiln);
        }
        finally { Backend.Current = previous; QueriesNative.Forget(); }
    }

    [Fact]
    public void A_box_of_cells_reads_x_first_then_y_then_z_and_all_or_nothing()
    {
        WithBoxTable(_ =>
        {
            var read = Queries.ReadCells(WorldKind.Client, A, 3, 2, 2);
            Assert.Equal((2u, 3u, 2u, 2u), (LastBox.World, LastBox.SizeX, LastBox.SizeY, LastBox.SizeZ));
            Assert.Equal((1000.0, 40.0, 2000.0), (LastBox.From.X, LastBox.From.Y, LastBox.From.Z));
            Assert.Equal((true, 0.5, 3, 2, 2, 12), (read.Ok, read.CellSize, read.SizeX, read.SizeY, read.SizeZ, read.Cells.Length));
            Assert.Equal((ushort)0, read[0, 0, 0]);
            Assert.Equal((ushort)2, read[2, 0, 0]);
            Assert.Equal((ushort)3, read[0, 1, 0]);
            Assert.Equal((ushort)11, read[2, 1, 1]);
            Assert.Throws<ArgumentOutOfRangeException>(() => read[3, 0, 0]);
            Assert.Throws<ArgumentOutOfRangeException>(() => read[0, -1, 0]);

            // not loaded is not "empty": no cells at all
            Refusal = "NotLoaded";
            var far = Queries.ReadCells(WorldKind.Client, A, 3, 2, 2);
            Assert.Equal((false, "NotLoaded", 0, 0), (far.Ok, far.Reason, far.SizeX, far.Cells.Length));
            Assert.Throws<ArgumentOutOfRangeException>(() => far[0, 0, 0]);

            Assert.Throws<ArgumentException>(() => Queries.ReadCells(WorldKind.Client, A, 0, 1, 1));
            Assert.Throws<ArgumentException>(() => Queries.ReadCells(WorldKind.Client, A, 1, Queries.MaxCellsPerSide + 1, 1));
            Assert.Throws<InvalidOperationException>(() => Queries.ReadCells(WorldKind.Server, A, 1, 1, 1));
        });
    }

    [Fact]
    public void A_large_box_that_is_not_loaded_makes_no_room_for_its_cells()
    {
        WithBoxTable(_ =>
        {
            const int side = Queries.MaxCellsPerSide;
            var read = Queries.ReadCells(WorldKind.Client, A, side, side, side);
            Assert.Equal((true, side * side * side, 2), (read.Ok, read.Cells.Length, Boxes));
            Assert.Equal(ushort.MaxValue, read.Cells.Span[^1]);

            Refusal = "NotLoaded";
            Queries.ReadCells(WorldKind.Client, A, side, side, side);  // its reason's text is made once
            var before = GC.GetAllocatedBytesForCurrentThread();
            var far = Queries.ReadCells(WorldKind.Client, A, side, side, side);
            var made = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal((false, "NotLoaded", 0), (far.Ok, far.Reason, far.Cells.Length));
            Assert.True(made < 100_000, $"{made} bytes for a no");
        });
    }

    [Fact]
    public void Whether_an_area_is_loaded_is_yes_no_or_not_known()
    {
        WithBoxTable(_ =>
        {
            Assert.True(Queries.IsAreaLoaded(WorldKind.Client, A));
            Assert.Equal((1, 65u, 1u, 65u), (Boxes, LastBox.SizeX, LastBox.SizeY, LastBox.SizeZ));
            Assert.Equal((984.0, 40.0, 1984.0), (LastBox.From.X, LastBox.From.Y, LastBox.From.Z));
            Boxes = 0;
            Assert.True(Queries.IsAreaLoaded(WorldKind.Client, A, Queries.MaxLoadedRadius));
            Assert.Equal((9, 1u, 1u), (Boxes, LastBox.SizeX, LastBox.SizeZ));  // cut into boxes the table takes

            Refusal = "NotLoaded";
            Assert.False(Queries.IsAreaLoaded(WorldKind.Client, A));
            Refusal = "WorldNotReady";
            Assert.Null(Queries.IsAreaLoaded(WorldKind.Client, A));
            Refusal = "OutOfGrid";
            Assert.Null(Queries.IsAreaLoaded(WorldKind.Client, A));
            (Answer, Refusal) = (QueriesNative.Unavailable, "");
            Assert.Null(Queries.IsAreaLoaded(WorldKind.Client, A));

            Assert.Throws<ArgumentException>(() => Queries.IsAreaLoaded(WorldKind.Client, A, -1));
            Assert.Throws<ArgumentException>(() => Queries.IsAreaLoaded(WorldKind.Client, A, Queries.MaxLoadedRadius + 1));
        });
    }

    [Fact]
    public void An_older_service_has_no_box_so_an_area_is_not_known()
    {
        WithTable(_ =>
        {
            Assert.Null(Queries.IsAreaLoaded(WorldKind.Client, A));
            Assert.Equal("queries.cells", Assert.Throws<KilnUnavailableException>(() => Queries.ReadCells(WorldKind.Client, A, 1, 1, 1)).Capability);
            Assert.True(Queries.GroundHeight(WorldKind.Client, A).Found);  // what it has still works
        });
    }

    [Fact]
    public void Without_the_table_an_area_is_not_known()
    {
        using var kiln = new KilnHarness();
        kiln.Step(2);
        Assert.Null(Queries.IsAreaLoaded(WorldKind.Client, A));
    }

    [Fact]
    public void The_mirror_is_the_headers_records()
    {
        Assert.Equal(48, sizeof(QueriesNative.BoxRequest));
        Assert.Equal(56, sizeof(QueriesNative.BoxResult));
        Assert.Equal(32, sizeof(QueriesNative.CellsTableWithBox));
        Assert.Equal(40, sizeof(QueriesNative.GroundRequest));
        Assert.Equal(48, sizeof(QueriesNative.GroundResult));
        Assert.Equal(96, sizeof(QueriesNative.CastRequest));
        Assert.Equal(72, sizeof(QueriesNative.CastResult));
        Assert.Equal(24, sizeof(QueriesNative.CellsTable));
    }

    [Fact]
    public void Without_the_table_the_numbers_are_checked_and_then_the_row_names_itself()
    {
        using var kiln = new KilnHarness();
        kiln.Step(2);
        Assert.False(kiln.Run(() => Queries.CellsAvailable));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.GroundHeight(WorldKind.Server, new WorldPosition(double.NaN, 0, 0))));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.GroundHeight(WorldKind.Server, A, 0)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.GroundHeight(WorldKind.Server, A, 300)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.GroundHeight(WorldKind.Menu, A)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.ShapeCast(WorldKind.Server, A, new WorldPosition(1100, 40, 2000), CastShape.Ball(1))));
        Assert.Equal("queries.cells", Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Queries.GroundHeight(WorldKind.Server, A))).Capability);
        Assert.Equal("queries.cells", Assert.Throws<KilnUnavailableException>(() => Queries.GroundHeight(WorldKind.Client, A)).Capability);
    }

    [Fact]
    public void A_ball_and_a_box_are_no_bigger_than_the_cast_takes()
    {
        Assert.Throws<ArgumentException>(() => CastShape.Ball(-0.1));
        Assert.Throws<ArgumentException>(() => CastShape.Ball(Queries.MaxCastSize + 0.1));
        Assert.Throws<ArgumentException>(() => CastShape.Ball(double.NaN));
        Assert.Throws<ArgumentException>(() => CastShape.Box(1, 5, 1));
        Assert.Throws<ArgumentException>(() => CastShape.Box(1, 1, 1, double.PositiveInfinity));
        var box = CastShape.Box(2, 0.5, 1, 450);
        Assert.True(box.IsBox);
        Assert.Equal((2, 0.5, 1, 90), (box.HalfX, box.HalfY, box.HalfZ, box.YawDegrees));
        Assert.Equal((false, 0.75, 0, 0), (CastShape.Ball(0.75).IsBox, CastShape.Ball(0.75).HalfX, CastShape.Ball(0.75).HalfY, CastShape.Ball(0.75).HalfZ));
    }

    [Fact]
    public void Ground_height_asks_the_world_named_and_reads_the_answer()
    {
        WithTable(kiln =>
        {
            var server = kiln.Run(() => Queries.GroundHeight(WorldKind.Server, A, 8));
            Assert.Equal((0u, 8.0, 40.0), (LastGround.World, LastGround.MaxDown, LastGround.From.Y));
            Assert.Equal((true, true, 38.75), (server.Ok, server.Found, server.Height));
            Assert.True(server.OnBuilding);
            Assert.False(server.Inside);
            // the client's from any thread; the prediction world's ground is the client's
            Assert.True(Queries.GroundHeight(WorldKind.Client, A).Found);
            Assert.Equal((2u, 4.0), (LastGround.World, LastGround.MaxDown));
            Assert.True(Queries.GroundHeight(WorldKind.Prediction, A).Found);
            Assert.Equal(2u, LastGround.World);
            Refusal = "NotLoaded";
            var far = Queries.GroundHeight(WorldKind.Client, A);
            Assert.Equal((false, "NotLoaded", false, 0.0), (far.Ok, far.Reason, far.Found, far.Height));
        });
    }

    [Fact]
    public void The_server_world_is_the_tick_threads()
    {
        WithTable(kiln =>
        {
            Assert.Throws<InvalidOperationException>(() => Queries.GroundHeight(WorldKind.Server, A));
            Assert.Throws<InvalidOperationException>(() => Queries.ShapeCast(WorldKind.Server, A, B, CastShape.Ball(1)));
            (Answer, Refusal) = (QueriesNative.WrongThread, "InsideProgram");
            var e = Assert.Throws<InvalidOperationException>(() => kiln.Run(() => Queries.GroundHeight(WorldKind.Server, A)));
            Assert.Contains("inside a world program's update", e.Message);
            (Answer, Refusal) = (QueriesNative.Unavailable, "");
            Assert.Equal("queries.cells", Assert.Throws<KilnUnavailableException>(() => Queries.GroundHeight(WorldKind.Client, A)).Capability);
        });
    }

    [Fact]
    public void A_shape_cast_carries_the_shape_and_reads_how_far_it_is_free()
    {
        WithTable(_ =>
        {
            var hit = Queries.ShapeCast(WorldKind.Client, A, B, CastShape.Box(2, 0.5, 1, 90));
            Assert.Equal((2u, QueriesNative.Box, 2.0, 0.5, 1.0, 90.0), (LastCast.World, LastCast.Shape, LastCast.Half.X, LastCast.Half.Y, LastCast.Half.Z, LastCast.YawDegrees));
            Assert.Equal((1006.0, 2000.0), (LastCast.To.X, LastCast.To.Z));
            Assert.Equal((true, true, 2.5, 6.0, 1002.5), (hit.Ok, hit.Hit, hit.Distance, hit.Length, hit.Stop.X));
            Assert.False(hit.Free);
            Queries.ShapeCast(WorldKind.Client, A, B, CastShape.Ball(0.6));
            Assert.Equal((QueriesNative.Sphere, 0.6, 0.0), (LastCast.Shape, LastCast.Half.X, LastCast.Half.Y));
            Refusal = "NotLoaded";
            var unseen = Queries.ShapeCast(WorldKind.Client, A, B, CastShape.Ball(0.6));
            Assert.Equal((false, "NotLoaded", 2.5), (unseen.Ok, unseen.Reason, unseen.Distance));
            Assert.False(unseen.Free);
        });
    }

    [Fact]
    public void A_frame_of_questions_allocates_nothing()
    {
        WithTable(_ =>
        {
            var shape = CastShape.Ball(0.5);
            Queries.GroundHeight(WorldKind.Client, A);
            Queries.ShapeCast(WorldKind.Client, A, B, shape);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 40; i++)
            {
                Queries.GroundHeight(WorldKind.Client, A);
                Queries.ShapeCast(WorldKind.Client, A, B, shape);
            }
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 4096);
            // nor does a frame that is refused (a world that is still loading)
            foreach (var refusal in new[] { "NotLoaded", "WorldNotReady", "OutOfGrid" })
            {
                Refusal = refusal;
                Assert.Equal(refusal, Queries.GroundHeight(WorldKind.Client, A).Reason);
                before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < 400; i++)
                {
                    Queries.GroundHeight(WorldKind.Client, A);
                    Queries.ShapeCast(WorldKind.Client, A, B, shape);
                }
                Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 4096);
            }
            Refusal = "SomethingNew";
            Assert.Equal("SomethingNew", Queries.GroundHeight(WorldKind.Client, A).Reason);
        });
    }
}

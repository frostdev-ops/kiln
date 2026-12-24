// SPDX-License-Identifier: MIT
// Creatures.MakeNoise and CreatureRef.LastNoise (since 1.0, kiln#425) over a fake kiln.creatures table matching the
// native ABI (native/core/abi/services/kiln_creatures.h, offset 576/584, sizeof 592).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

[Collection("UnreadableValue")]
public sealed unsafe class NoiseTests
{
    private sealed record FakeNoise(uint Source, double X, double Y, double Z, float Range, float Awareness, uint Flags);
    private sealed record FakeHeard(uint Flags, uint Source, WorldPosition Position, WorldPosition ReactPosition, long Time);

    private static readonly List<FakeNoise> Sent = [];
    private static readonly Dictionary<uint, FakeHeard> Heard = [];
    private static int _makeAnswer, _readAnswer;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeMakeNoise(NoiseNative.Request* r)
    {
        if (_makeAnswer != CreaturesNative.Ok) return _makeAnswer;
        if (r == null || r->Size < (uint)sizeof(NoiseNative.Request)) return CreaturesNative.InvalidArgument;
        Sent.Add(new(r->Source, r->X, r->Y, r->Z, r->Range, r->Awareness, r->Flags));
        return CreaturesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeLastNoise(uint e, NoiseNative.LastNoiseOut* o)
    {
        if (_readAnswer != CreaturesNative.Ok) return _readAnswer;
        if (o == null || o->Size < (uint)sizeof(NoiseNative.LastNoiseOut)) return CreaturesNative.InvalidArgument;
        o->Flags = 0;
        o->Source = 0;
        if (Heard.TryGetValue(e, out var h))
        {
            o->Flags = h.Flags;
            o->Source = h.Source;
            o->PosX = h.Position.X; o->PosY = h.Position.Y; o->PosZ = h.Position.Z;
            o->ReactX = h.ReactPosition.X; o->ReactY = h.ReactPosition.Y; o->ReactZ = h.ReactPosition.Z;
            o->LastSuspiciousTime = h.Time;
        }
        return CreaturesNative.Ok;
    }

    private static void WithFakeTable(Action<KilnHarness> run, int makeAnswer = CreaturesNative.Ok, int readAnswer = CreaturesNative.Ok, bool older = false)
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(1);
        var size = older ? 576 : sizeof(NoiseNative.Table);
        var table = (NoiseNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(NoiseNative.Table));
        table->Header.Size = (uint)size;
        table->Header.Version = 1;
        if (!older)
        {
            table->MakeNoise = &FakeMakeNoise;
            table->LastNoise = &FakeLastNoise;
        }
        var restore = new List<(FieldInfo Field, object? Was)>();
        void Swap(Type type, string field, object? value)
        {
            var f = type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(type.Name, field);
            restore.Add((f, f.GetValue(null)));
            f.SetValue(null, value);
        }
        Sent.Clear();
        Heard.Clear();
        _makeAnswer = makeAnswer;
        _readAnswer = readAnswer;
        try
        {
            Swap(typeof(CreaturesNative), "_t", Pointer.Box(table, typeof(CreaturesNative.Table*)));
            Swap(typeof(Creatures), "_listening", 1);
            run(kiln);
        }
        finally
        {
            for (var i = restore.Count - 1; i >= 0; i--) restore[i].Field.SetValue(null, restore[i].Was);
            NativeMemory.Free(table);
        }
    }

    [Fact]
    public void Native_ABI_sizes_and_offsets_match_header()
    {
        Assert.Equal(592, sizeof(NoiseNative.Table));
        Assert.Equal(576, (int)Marshal.OffsetOf<NoiseNative.Table>(nameof(NoiseNative.Table.MakeNoise)));
        Assert.Equal(584, (int)Marshal.OffsetOf<NoiseNative.Table>(nameof(NoiseNative.Table.LastNoise)));
        Assert.Equal(48, sizeof(NoiseNative.Request));
        Assert.Equal(72, sizeof(NoiseNative.LastNoiseOut));
    }

    [Fact]
    public void MakeNoise_sends_position_range_source_awareness_and_sneaking()
    {
        WithFakeTable(kiln =>
        {
            var at = new WorldPosition(10.5, 4.0, -7.25);
            kiln.Run(() => Creatures.MakeNoise(at, 20f));
            var n1 = Assert.Single(Sent);
            Assert.Equal(0u, n1.Source);
            Assert.Equal((10.5, 4.0, -7.25), (n1.X, n1.Y, n1.Z));
            Assert.Equal(20f, n1.Range);
            Assert.Equal(Creatures.DefaultNoiseAwareness, n1.Awareness);
            Assert.Equal(0u, n1.Flags);

            kiln.Run(() => Creatures.MakeNoise(at, 12f, source: new EntityId(7), awareness: 0.4f, sneaking: true));
            Assert.Equal(2, Sent.Count);
            var n2 = Sent[1];
            Assert.Equal(7u, n2.Source);
            Assert.Equal(12f, n2.Range);
            Assert.Equal(0.4f, n2.Awareness);
            Assert.Equal(NoiseNative.FlagSneaking, n2.Flags);
        });
    }

    [Fact]
    public void MakeNoise_validates_arguments_and_thread()
    {
        WithFakeTable(kiln =>
        {
            var ok = new WorldPosition(1, 2, 3);
            Assert.Throws<ArgumentException>(() => kiln.Run(() => Creatures.MakeNoise(new WorldPosition(double.NaN, 0, 0), 10f)));
            Assert.Throws<ArgumentException>(() => kiln.Run(() => Creatures.MakeNoise(new WorldPosition(double.MaxValue, 0, 0), 10f)));
            Assert.Throws<ArgumentException>(() => kiln.Run(() => Creatures.MakeNoise(new WorldPosition(0, 0, -2_000_000), 10f)));
            Assert.Throws<ArgumentException>(() => kiln.Run(() => Creatures.MakeNoise(ok, 0f)));
            Assert.Throws<ArgumentException>(() => kiln.Run(() => Creatures.MakeNoise(ok, -5f)));
            Assert.Throws<ArgumentException>(() => kiln.Run(() => Creatures.MakeNoise(ok, float.PositiveInfinity)));
            Assert.Throws<ArgumentException>(() => kiln.Run(() => Creatures.MakeNoise(ok, 10f, awareness: -0.1f)));
            Assert.Throws<ArgumentException>(() => kiln.Run(() => Creatures.MakeNoise(ok, 10f, awareness: float.NaN)));

            // Off-tick refusal
            Assert.Throws<InvalidOperationException>(() => Creatures.MakeNoise(ok, 10f));
            Assert.Empty(Sent);

            // Range/awareness beyond tested game values still pass through (native warns once)
            kiln.Run(() => Creatures.MakeNoise(ok, 120f, awareness: 2.5f));
            var loud = Assert.Single(Sent);
            Assert.Equal(120f, loud.Range);
            Assert.Equal(2.5f, loud.Awareness);
        });
    }

    [Fact]
    public void LastNoise_reads_heard_noise_and_returns_null_when_unheard_or_not_found()
    {
        WithFakeTable(kiln =>
        {
            var e = new EntityId(10050);
            Assert.Null(kiln.Run(() => Creatures.Of(e).LastNoise));

            var pos = new WorldPosition(15.5, 2.0, -4.5);
            var react = new WorldPosition(16.0, 2.0, -4.0);
            Heard[e.Value] = new(
                NoiseNative.OutHeard | NoiseNative.OutLatestSuspicion | NoiseNative.OutHasReactPos,
                7u, pos, react, 123456789L);

            var info = kiln.Run(() => Creatures.Of(e).LastNoise);
            Assert.NotNull(info);
            Assert.Equal(e, info!.Creature);
            Assert.Equal(pos, info.Position);
            Assert.Equal(react, info.ReactPosition);
            Assert.Equal(new EntityId(7), info.Source);
            Assert.True(info.IsLatestSuspicion);
            Assert.False(string.IsNullOrWhiteSpace(info.DisplayName));
            Assert.Contains("Noise from", info.DisplayName);

            // Anonymous noise without react position or latest suspicion
            Heard[e.Value] = new(NoiseNative.OutHeard, 0u, pos, default, 0L);
            var anon = kiln.Run(() => Creatures.Of(e).LastNoise);
            Assert.NotNull(anon);
            Assert.Equal(EntityId.None, anon!.Source);
            Assert.Null(anon.ReactPosition);
            Assert.False(anon.IsLatestSuspicion);
            Assert.Contains("Noise at", anon.DisplayName);

            // Despawned source (OutSourceGone): Source is EntityId.None while Position stays readable
            Heard[e.Value] = new(NoiseNative.OutHeard | NoiseNative.OutSourceGone, 0u, pos, react, 999L);
            var gone = kiln.Run(() => Creatures.Of(e).LastNoise);
            Assert.NotNull(gone);
            Assert.Equal(EntityId.None, gone!.Source);
            Assert.Equal(pos, gone.Position);
            Assert.False(string.IsNullOrWhiteSpace(gone.DisplayName));
            Assert.Contains("Noise at", gone.DisplayName);
        });

        WithFakeTable(kiln => Assert.Null(kiln.Run(() => Creatures.Of(new EntityId(99)).LastNoise)),
            readAnswer: CreaturesNative.NotFound);
    }

    [Fact]
    public void Older_table_and_unavailable_throw_KilnUnavailableException_and_late_calls_are_ignored()
    {
        WithFakeTable(kiln =>
        {
            Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Creatures.MakeNoise(new WorldPosition(0, 0, 0), 10f)));
            Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Creatures.Of(new EntityId(10000)).LastNoise));
        }, older: true);

        WithFakeTable(kiln =>
        {
            Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Creatures.MakeNoise(new WorldPosition(0, 0, 0), 10f)));
            Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Creatures.Of(new EntityId(10000)).LastNoise));
        }, makeAnswer: CreaturesNative.Unavailable, readAnswer: CreaturesNative.Unavailable);

        WithFakeTable(kiln =>
        {
            var e = new EntityId(10000);
            var mod = new ModContext(new ModInfo("noise-late", "noise-late", "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath());
            kiln.Run(() =>
            {
                LateCalls.LateCall(mod, () => Creatures.MakeNoise(new WorldPosition(1, 2, 3), 10f), () => Sent.Count, LateCallShapes.OnTick);
                LateCalls.LateCall(mod, () => _ = Creatures.Of(e).LastNoise, () => 0, LateCallShapes.OnTick);
            });
            Assert.Empty(Sent);
        });
    }
}

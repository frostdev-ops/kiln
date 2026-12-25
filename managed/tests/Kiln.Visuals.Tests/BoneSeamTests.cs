// SPDX-License-Identifier: MIT
// The C# side whole, as a mod uses it, down to the bytes native is handed: CharacterBones and a body's proportions through the
// real sinks into tables of the test's own. The bytes are native/services/visuals/tests/data/bone_rows.txt, which is written
// from the C headers (make_bone_rows.py) and which native's tests read, so the two sides can't drift apart unseen.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed unsafe class BoneSeamTests : IDisposable
{
    // per call: the character and the rows' bytes
    private static readonly Dictionary<string, (uint Entity, string Hex)> Given = [];
    private static readonly List<string> Order = [];
    private static readonly EntityId P = new(10);

    private readonly FakeBoneHost _host = new();
    private readonly OwnBonesNative.Table* _own;
    private readonly PlayerBonesNative.Table* _player;
    private readonly string _folder = Directory.CreateTempSubdirectory("kiln-bone-seam").FullName;

    private sealed class ProportionHost(IProportionSink sink) : IProportionHost
    {
        public bool IsServer => true;
        public bool IsClient => true;
        public uint ClientWorldSession => 1;
        public int MaxMessageBytes => ProportionWire.MaxMessageBytes;
        public void Broadcast(ushort message, byte[] body) { }
        public void Send(object peer, ushort message, byte[] body) { }
        public IProportionSink? Sink => sink;
        public void Log(LogLevel level, string text) { }
    }

    public BoneSeamTests()
    {
        Given.Clear();
        Order.Clear();
        _own = (OwnBonesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(OwnBonesNative.Table));
        _own->Header = new ServiceHeader { Size = (uint)sizeof(OwnBonesNative.Table), Version = OwnBonesNative.Version };
        _own->SetSets = &OwnSets;
        _own->SetClips = &OwnClips;
        _own->SetPlayerSkeleton = &Skeleton;
        _own->SetPlaying = &OwnPlaying;
        _own->SetTurns = &OwnTurns;
        _player = (PlayerBonesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(PlayerBonesNative.Table));
        _player->Header = new ServiceHeader { Size = (uint)sizeof(PlayerBonesNative.Table), Version = PlayerBonesNative.Version };
        _player->Clips = &PlayerClips;
        _player->Playing = &PlayerPlaying;
        _player->Turns = &PlayerTurns;
        _player->Proportions = &Proportions;
        BoneCatalog.Reset();
        BoneRuntime.Reset(_host);
        var player = new PlayerBonesNative(_player);
        (BoneSinks.Own, BoneSinks.Player) = (new OwnBonesNative(_own), player);
        ProportionSync.Reset(new ProportionHost(player));
        CharacterBones.CallerOverride = () => "m";
    }

    public void Dispose()
    {
        CharacterBones.CallerOverride = null;
        (BoneSinks.Own, BoneSinks.Player) = (null, null);
        BoneCatalog.Reset();
        BoneRuntime.Reset();
        ProportionSync.Reset();
        NativeMemory.Free(_own);
        NativeMemory.Free(_player);
        Directory.Delete(_folder, recursive: true);
    }

    private static int Take(string what, uint entity, void* rows, uint count, uint rowSize)
    {
        Given[what] = (entity, Convert.ToHexStringLower(new ReadOnlySpan<byte>(rows, (int)(count * rowSize))));
        Order.Add(what);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OwnSets(ulong owner, OwnBonesNative.FileRow* rows, uint count, uint size) => Files("own.sets", count);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OwnClips(ulong owner, OwnBonesNative.FileRow* rows, uint count, uint size) => Files("own.clips", count);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlayerClips(ulong owner, PlayerBonesNative.FileRow* rows, uint count, uint size) => Files("player.clips", count);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Skeleton(ulong owner, ushort* parents, uint count) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OwnPlaying(ulong owner, uint entity, OwnBonesNative.ClipRow* rows, uint count, uint size) => Take("own.playing", entity, rows, count, size);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OwnTurns(ulong owner, uint entity, OwnBonesNative.TurnRow* rows, uint count, uint size) => Take("own.turns", entity, rows, count, size);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlayerPlaying(ulong owner, uint entity, PlayerBonesNative.ClipRow* rows, uint count, uint size) => Take("player.playing", entity, rows, count, size);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlayerTurns(ulong owner, uint entity, PlayerBonesNative.TurnRow* rows, uint count, uint size) => Take("player.turns", entity, rows, count, size);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Proportions(ulong owner, uint entity, PlayerBonesNative.SizeRow* rows, uint count, uint size) => Take("player.proportions", entity, rows, count, size);

    private static int Files(string what, uint count)
    {
        if (count != 0) Order.Add(what);
        return 0;
    }

    private string Cooked(string name)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, name);
        return path;
    }

    private static Dictionary<string, string> Expected([CallerFilePath] string self = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "../../.."));
        return File.ReadAllLines(Path.Combine(root, "native/services/visuals/tests/data/bone_rows.txt"))
            .Select(l => l.Split(' ')).ToDictionary(l => l[0], l => l[1]);
    }

    [Fact]
    public void What_a_mod_asks_for_reaches_native_as_the_headers_lay_it_out()
    {
        BoneEntries.Set("m", "frill", ["a", "b"]);
        BoneCatalog.Register(BoneCatalog.FindSet("m:frill")! with { Cooked = Cooked("frill.kbones") });
        BoneEntries.Clip("m", "both", own: BoneCatalog.FindSet("m:frill"), order: 5);
        BoneCatalog.Register(BoneCatalog.FindClip("m:both")! with { Cooked = Cooked("both.kbclip") });
        BoneEntries.Clip("m", "walk", order: 1);
        BoneCatalog.Register(BoneCatalog.FindClip("m:walk")! with { Cooked = Cooked("walk.kbclip") });

        Assert.True(CharacterBones.Play(P, "both", new BonePlayOptions { Weight = 0.5f, Speed = 2, Fade = 1 }));
        Assert.True(CharacterBones.SetPlace(P, "walk", 0.25f));
        _host.NowMs += 250;
        Assert.True(CharacterBones.Stop(P, "both", 0.5f));
        Assert.True(CharacterBones.Set(P, "j17_Head", new BoneTurn { Rotation = new Quaternion(0, 0.6f, 0, 0.8f), Weight = 0.5f }));
        Assert.True(CharacterBones.Set(P, "frill/b", new BoneTurn { Offset = new(1, 2, 3), Scale = new(2, 2, 2), Replaces = true }));
        ProportionSync.Set(P, new BodyShape { Proportions = new() { Legs = new(0.75f, 1.3f) } });

        var expected = Expected();
        Assert.Equal(expected.Keys.Order(), Given.Keys.Order());
        foreach (var (what, hex) in expected)
        {
            Assert.Equal(P.Value, Given[what].Entity);
            Assert.True(hex == Given[what].Hex, $"{what}\nexpected {hex}\nis       {Given[what].Hex}");
        }
        // native learns of the files before any row names one of them
        Assert.True(Order.IndexOf("own.sets") >= 0 && Order.IndexOf("own.sets") < Order.IndexOf("own.clips"));
        Assert.True(Order.IndexOf("own.clips") < Order.IndexOf("own.playing"));
        Assert.True(Order.IndexOf("player.clips") >= 0 && Order.IndexOf("player.clips") < Order.IndexOf("player.playing"));
    }
}

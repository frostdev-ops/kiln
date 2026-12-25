// SPDX-License-Identifier: MIT
// What the bone tests run against: a game of their own behind BoneRuntime, sinks that record what native would get, and
// catalogue entries as the blocks boneSets and boneClips make them.
using System.Numerics;
using Kiln;

namespace VisualsTests;

internal sealed class FakeBoneHost : IBoneHost
{
    public bool IsServer { get; set; } = true;
    public bool IsClient { get; set; } = true;
    public uint ClientWorldSession { get; set; } = 1;
    public uint ServerWorldSession { get; set; } = 1;
    public int MaxMessageBytes { get; set; } = BoneWire.MaxMessageBytes;
    public long NowMs { get; set; } = 1000;
    public long TickMs { get; set; } = 500;
    public readonly HashSet<uint> Characters = [10, 11];
    public readonly List<(ushort Message, byte[] Body)> Broadcasts = [];
    public readonly List<(object Peer, ushort Message, byte[] Body)> Sent = [];
    public readonly List<KilnEvent> Raised = [];
    public readonly List<string> Logs = [];

    public bool Exists(EntityId entity) => Characters.Contains(entity.Value);
    public void Broadcast(ushort message, byte[] body) => Broadcasts.Add((message, body));
    public void Send(object peer, ushort message, byte[] body) => Sent.Add((peer, message, body));
    public void Raise(KilnEvent ev) => Raised.Add(ev);
    public void Log(LogLevel level, string text) => Logs.Add($"{level}: {text}");

    /// <summary>The events so far as "started mod:clip" and "ended mod:clip".</summary>
    public string[] Events() => Raised.Select(e => e switch
    {
        BoneClipStartedEvent s => $"started {s.Clip}",
        BoneClipEndedEvent x => $"ended {x.Clip}",
        _ => e.GetType().Name,
    }).ToArray();
}

internal sealed class RecordingSink : IBoneSink
{
    public IReadOnlyList<BoneSetFile> SetFiles = [];
    public IReadOnlyList<BoneClipFile> ClipFiles = [];
    /// <summary>What each character plays and is turned by, as last told (an empty list stays).</summary>
    public readonly Dictionary<uint, IReadOnlyList<BoneClipRow>> Clip = [];
    public readonly Dictionary<uint, IReadOnlyList<BoneTurnRow>> Turn = [];
    public int Calls;
    public BoneDrawnRow? Bone;

    public void Sets(IReadOnlyList<BoneSetFile> sets) { Calls++; SetFiles = sets; }
    public void Clips(IReadOnlyList<BoneClipFile> clips) { Calls++; ClipFiles = clips; }
    public void Playing(uint entity, IReadOnlyList<BoneClipRow> rows) { Calls++; Clip[entity] = [.. rows]; }
    public void Turns(uint entity, IReadOnlyList<BoneTurnRow> rows) { Calls++; Turn[entity] = [.. rows]; }

    public bool Drawn(uint entity, uint set, uint joint, out BoneDrawnRow bone)
    {
        bone = Bone ?? default;
        return Bone is not null;
    }
}

internal static class BoneEntries
{
    public static BoneSetEntry Set(string mod, string name, string[] bones, string[]? swinging = null, bool cooked = true)
    {
        var e = new BoneSetEntry(mod, name, BoneCatalog.Number($"{mod}:{name}"), "Set " + name, bones,
            cooked ? bones.Select((b, i) => (b, i)).ToDictionary(x => x.b, x => 102 + x.i) : new Dictionary<string, int>(),
            new HashSet<string>(swinging ?? []), cooked ? $"/mods/{mod}/{name}.kbones" : "");
        BoneCatalog.Register(e);
        return e;
    }

    public static BoneClipEntry Clip(string mod, string name, bool player = true, BoneSetEntry? own = null, float seconds = 2,
        bool loop = true, int order = 0, float fade = 0.2f, bool cooked = true)
    {
        var e = new BoneClipEntry(mod, name, BoneCatalog.Number($"{mod}:{name}"), "Clip " + name, own?.Number ?? 0,
            own?.Full ?? "", [], seconds, loop, 1, 1, fade, order, player, own is not null, cooked ? $"/mods/{mod}/{name}.kbclip" : "");
        BoneCatalog.Register(e);
        return e;
    }
}

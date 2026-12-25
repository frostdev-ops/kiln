// SPDX-License-Identifier: MIT
// What the blocks boneSets and boneClips read from files: the node names and animations of a glTF file (every side; a
// dedicated server cooks nothing), and of the cooked .kbones and .kbclip files the parts the managed side needs (a game
// client). The layouts are the cook's; the native side reads the rest of them.
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>A glTF file's nodes and animations, without its buffers.</summary>
internal sealed class BoneGltf
{
    private const int MaxNodes = 65535;

    public required string[] Names { get; init; }
    public required int[] Parents { get; init; }
    /// <summary>Nodes that are a mesh or a camera: never a bone.</summary>
    public required bool[] Things { get; init; }
    /// <summary>Each animation: its name, the nodes it has a channel for, and its first and last key time in seconds.</summary>
    public required IReadOnlyList<(string Name, IReadOnlyList<int> Targets, double Start, double End)> Animations { get; init; }

    /// <summary>The joint of the player's skeleton a node name stands for ("j17", "j17_Head"); null for any other name.</summary>
    public static int? PlayerJoint(string name) =>
        !BodyBoneNames.Groups.ContainsKey(name) && BodyBoneNames.Of(name) is [var joint] ? joint : null;

    /// <summary>A node that hangs below a bone of the player's and is none itself: a bone of the mod's own.</summary>
    public bool IsOwn(int node)
    {
        if (Things[node] || Names[node].Length == 0 || PlayerJoint(Names[node]) != null) return false;
        for (int at = Parents[node], steps = 0; at >= 0 && steps < Names.Length; at = Parents[at], steps++)
            if (PlayerJoint(Names[at]) != null) return true;
        return false;
    }

    public static BoneGltf Read(string file)
    {
        var bytes = File.ReadAllBytes(file);
        JsonNode? doc;
        if (bytes.Length >= 20 && bytes.AsSpan(0, 4).SequenceEqual("glTF"u8))
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12));
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16)) != 0x4E4F534A || length <= 0 || length > bytes.Length - 20)
                throw new InvalidDataException("no JSON chunk");
            doc = JsonNode.Parse(Encoding.UTF8.GetString(bytes, 20, length));
        }
        else doc = JsonNode.Parse(bytes);
        if (doc is not JsonObject root || root["nodes"] is not JsonArray nodes || nodes.Count is 0 or > MaxNodes)
            throw new InvalidDataException("no nodes");
        var names = new string[nodes.Count];
        var parents = new int[nodes.Count];
        var things = new bool[nodes.Count];
        Array.Fill(parents, -1);
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i] as JsonObject ?? throw new InvalidDataException("a node is not an object");
            names[i] = (string?)node["name"] ?? "";
            things[i] = node["mesh"] != null || node["camera"] != null;
            if (node["children"] is JsonArray kids)
                foreach (var k in kids)
                {
                    var child = (int)k!;
                    if (child < 0 || child >= nodes.Count) throw new InvalidDataException("a child that is no node");
                    parents[child] = i;
                }
        }
        var accessors = root["accessors"] as JsonArray;
        var animations = new List<(string, IReadOnlyList<int>, double, double)>();
        foreach (var a in root["animations"] as JsonArray ?? [])
        {
            var channels = a?["channels"] as JsonArray ?? [];
            var samplers = a?["samplers"] as JsonArray ?? [];
            var targets = new SortedSet<int>();
            double start = double.MaxValue, end = double.MinValue;
            foreach (var channel in channels)
            {
                if ((string?)channel?["target"]?["path"] is not ("rotation" or "translation" or "scale")) continue;
                if (channel["target"]!["node"] is not { } target) continue;
                var node = (int)target;
                if (node < 0 || node >= nodes.Count) throw new InvalidDataException("an animation moves a node that isn't there");
                targets.Add(node);
                var sampler = (int?)channel["sampler"] is { } s && s >= 0 && s < samplers.Count ? samplers[s] : throw new InvalidDataException("a channel without its sampler");
                var input = (int?)sampler?["input"] is { } x && accessors != null && x >= 0 && x < accessors.Count ? accessors[x] : throw new InvalidDataException("a sampler without its times");
                if (input?["min"] is not JsonArray { Count: > 0 } lo || input["max"] is not JsonArray { Count: > 0 } hi) throw new InvalidDataException("key times without min and max");
                start = Math.Min(start, (double)lo[0]!);
                end = Math.Max(end, (double)hi[0]!);
            }
            if (targets.Count == 0) start = end = 0;
            animations.Add(((string?)a?["name"] ?? "", targets.ToList(), start, end));
        }
        return new BoneGltf { Names = names, Parents = parents, Things = things, Animations = animations };
    }

    /// <summary>True for what <see cref="Read"/> throws at a file that isn't one.</summary>
    public static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
        or InvalidOperationException or FormatException or OverflowException or ArgumentException;
}

/// <summary>The cooked files, as far as the managed side reads them.</summary>
internal static class BoneCooked
{
    private const int SetHeader = 48, SetBone = 48, ClipHeader = 36, ClipTrack = 12;

    /// <summary><c>KBN1</c>: the own bones in order (their joint numbers are 102 on), which of them swing, and the set's number.</summary>
    public static (IReadOnlyList<string> Bones, IReadOnlySet<string> Swinging, uint Number) Set(byte[] b)
    {
        if (b.Length < SetHeader || !b.AsSpan(0, 4).SequenceEqual("KBN1"u8) || U16(b, 4) != 1 || U16(b, 6) != BodyBoneNames.Joints)
            throw new InvalidDataException("not a bone set of this version");
        int own = U16(b, 8), names = SetHeader + own * SetBone;
        if (own == 0 || names > b.Length) throw new InvalidDataException("cut off");
        var offsets = Enumerable.Range(0, own).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(SetHeader + i * SetBone + 44))).ToArray();
        // counted from the file's start, or from where the names begin (then the first name is at 0)
        var from = offsets.Min() == 0 ? names : 0;
        var bones = new List<string>(own);
        var swinging = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < own; i++)
        {
            var at = from + (long)offsets[i];
            var end = at >= names && at < b.Length ? Array.IndexOf(b, (byte)0, (int)at) : -1;
            if (end < 0) throw new InvalidDataException("a name outside the file");
            var name = Encoding.UTF8.GetString(b, (int)at, end - (int)at);
            bones.Add(name);
            if ((U16(b, SetHeader + i * SetBone + 2) & 1) != 0) swinging.Add(name);
        }
        return (bones, swinging, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(44)));
    }

    /// <summary><c>KBC1</c>: the joints the clip has tracks for, its length, and whether it moves the player's bones, the set's, or both.</summary>
    public static (IReadOnlyList<int> Joints, float Seconds, bool Player, bool Own) Clip(byte[] b)
    {
        if (b.Length < ClipHeader || !b.AsSpan(0, 4).SequenceEqual("KBC1"u8) || U16(b, 4) != 1)
            throw new InvalidDataException("not a bone clip of this version");
        int tracks = U16(b, 10), flags = U16(b, 14);
        var seconds = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(16));
        if (ClipHeader + tracks * ClipTrack > b.Length || !float.IsFinite(seconds) || seconds < 0) throw new InvalidDataException("cut off");
        var joints = Enumerable.Range(0, tracks).Select(i => (int)U16(b, ClipHeader + i * ClipTrack)).ToArray();
        return (joints, seconds, (flags & 2) != 0, (flags & 4) != 0);
    }

    private static ushort U16(byte[] b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at));
}

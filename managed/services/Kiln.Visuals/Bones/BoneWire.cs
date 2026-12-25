// SPDX-License-Identifier: MIT
// kiln:bones (since 0.2.0-dev.33.34): the bone clips each character plays, server -> Kiln clients. The server (a dedicated
// server or a host) holds one list per character; a Kiln client gets every list when the channel is ready, then the whole
// list of a character whenever it changes. A clip is a number (FNV-1a 32 of "mod:clip"), so every game that has the mod
// knows it; players without Kiln (no channel) get nothing.
//
// Frames (little-endian; strictly server -> client): u8 format (1), u8 flags, u16 count (of characters), then the body.
//   1 Snapshot: count character blocks. Flags bit 0 (Reset): the first frame of a snapshot, the client's table becomes exactly
//     what the snapshot holds. Later frames add to it.
//   2 Set: count character blocks, each replaces that character's list.
//   3 Clear: count u32 entities (no clip of theirs plays any more).
// A character block: u32 entity; u16 clips; u16 0; then clips x 28: u32 clip; u32 age_ms (since it started); u32 ending_ms
// (since it began to end; 0: it plays); f32 weight, speed, place (NaN: it runs), fade (seconds: in while it plays, out while it ends).
// Every decode checks the length, format, flags, counts, ids and factors before it returns; a bad frame changes nothing.
using System.Buffers.Binary;

namespace Kiln;

/// <summary>One clip of a character as kiln:bones carries it.</summary>
internal readonly record struct BoneWireClip(uint Clip, uint AgeMs, uint EndingMs, float Weight, float Speed, float Place, float Fade);

/// <summary>One character's whole list.</summary>
internal readonly record struct BoneWireEntity(uint Entity, IReadOnlyList<BoneWireClip> Clips);

internal static class BoneWire
{
    public const string Channel = "kiln:bones";
    public const string ChannelVersion = "1";
    public const byte Format = 1;
    public const ushort MsgSnapshot = 1;
    public const ushort MsgSet = 2;
    public const ushort MsgClear = 3;
    public const byte FlagReset = 1;
    public const int HeaderBytes = 4;
    public const int EntityBytes = 8;
    public const int ClipBytes = 28;
    public const int MaxMessageBytes = 64 * 1024;

    /// <summary>The clips of one character that fit a frame of <paramref name="limit"/> bytes: what a list is cut to.</summary>
    public static int ClipsPer(int limit) => Math.Max(1, (Math.Min(limit, MaxMessageBytes) - HeaderBytes - EntityBytes) / ClipBytes);

    /// <summary>A snapshot in frames: the first has <see cref="FlagReset"/> (an empty snapshot is one empty reset frame).</summary>
    public static List<byte[]> EncodeSnapshot(IReadOnlyList<BoneWireEntity> entities, int limit) => Pack(entities, limit, reset: true);

    /// <summary>Set frames for <paramref name="entities"/>, each with at least one clip.</summary>
    public static List<byte[]> EncodeSet(IReadOnlyList<BoneWireEntity> entities, int limit) => Pack(entities, limit, reset: false);

    /// <summary>Clear frames for <paramref name="entities"/>.</summary>
    public static List<byte[]> EncodeClear(IReadOnlyList<uint> entities, int limit)
    {
        var per = Math.Max(1, (Math.Min(limit, MaxMessageBytes) - HeaderBytes) / 4);
        var frames = new List<byte[]>();
        for (var at = 0; at < entities.Count; at += per)
        {
            var n = Math.Min(per, entities.Count - at);
            var b = new byte[HeaderBytes + n * 4];
            Header(b, 0, n);
            for (var i = 0; i < n; i++) BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(HeaderBytes + i * 4), entities[at + i]);
            frames.Add(b);
        }
        return frames;
    }

    // Whole character blocks per frame: a list is never split.
    private static List<byte[]> Pack(IReadOnlyList<BoneWireEntity> entities, int limit, bool reset)
    {
        var max = Math.Min(limit, MaxMessageBytes);
        var per = ClipsPer(max);
        var frames = new List<byte[]>();
        var at = 0;
        do
        {
            var size = HeaderBytes;
            var n = 0;
            while (at + n < entities.Count)
            {
                var block = EntityBytes + Math.Min(per, entities[at + n].Clips.Count) * ClipBytes;
                if (n > 0 && size + block > max) break;
                size += block;
                n++;
                if (n == ushort.MaxValue) break;
            }
            var b = new byte[size];
            Header(b, reset && at == 0 ? FlagReset : (byte)0, n);
            var o = HeaderBytes;
            for (var i = 0; i < n; i++)
            {
                var e = entities[at + i];
                var clips = Math.Min(per, e.Clips.Count);
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), e.Entity);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o + 4), (ushort)clips);
                o += EntityBytes;
                for (var c = 0; c < clips; c++, o += ClipBytes) Write(b.AsSpan(o, ClipBytes), e.Clips[c]);
            }
            frames.Add(b);
            at += n;
        } while (at < entities.Count);
        return frames;
    }

    private static void Write(Span<byte> s, in BoneWireClip c)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(s, c.Clip);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], c.AgeMs);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..], c.EndingMs);
        BinaryPrimitives.WriteSingleLittleEndian(s[12..], c.Weight);
        BinaryPrimitives.WriteSingleLittleEndian(s[16..], c.Speed);
        BinaryPrimitives.WriteSingleLittleEndian(s[20..], c.Place);
        BinaryPrimitives.WriteSingleLittleEndian(s[24..], c.Fade);
    }

    private static void Header(Span<byte> b, byte flags, int count)
    {
        b[0] = Format;
        b[1] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(b[2..], (ushort)count);
    }

    /// <summary>Reads a Snapshot or Set frame. False (and nothing out) when anything is off.</summary>
    public static bool TryDecodeLists(ReadOnlySpan<byte> body, bool snapshot, out bool reset, out BoneWireEntity[] entities)
    {
        reset = false;
        entities = [];
        if (!TryHeader(body, out var flags, out var count)) return false;
        if (flags != 0 && !(snapshot && flags == FlagReset)) return false;
        if (count == 0 && !(snapshot && flags == FlagReset)) return false;
        var list = new BoneWireEntity[count];
        var seen = new HashSet<uint>();
        var o = HeaderBytes;
        for (var i = 0; i < count; i++)
        {
            if (body.Length - o < EntityBytes) return false;
            var entity = BinaryPrimitives.ReadUInt32LittleEndian(body[o..]);
            var clips = BinaryPrimitives.ReadUInt16LittleEndian(body[(o + 4)..]);
            if (entity == 0 || !seen.Add(entity) || clips == 0 || BinaryPrimitives.ReadUInt16LittleEndian(body[(o + 6)..]) != 0) return false;
            o += EntityBytes;
            if (body.Length - o < clips * ClipBytes) return false;
            var rows = new BoneWireClip[clips];
            var ids = new HashSet<uint>();
            for (var c = 0; c < clips; c++, o += ClipBytes)
            {
                var s = body.Slice(o, ClipBytes);
                var row = new BoneWireClip(BinaryPrimitives.ReadUInt32LittleEndian(s), BinaryPrimitives.ReadUInt32LittleEndian(s[4..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(s[8..]), BinaryPrimitives.ReadSingleLittleEndian(s[12..]),
                    BinaryPrimitives.ReadSingleLittleEndian(s[16..]), BinaryPrimitives.ReadSingleLittleEndian(s[20..]),
                    BinaryPrimitives.ReadSingleLittleEndian(s[24..]));
                if (row.Clip == 0 || !ids.Add(row.Clip) || !(row.Weight is >= 0f and <= 1f) || !(row.Speed >= 0f) || float.IsInfinity(row.Speed) ||
                    !(float.IsNaN(row.Place) || row.Place is >= 0f and <= 1f) || !(row.Fade >= 0f) || float.IsInfinity(row.Fade))
                    return false;
                rows[c] = row;
            }
            list[i] = new BoneWireEntity(entity, rows);
        }
        if (!VisualsWire.EndsAt(body, o)) return false;
        reset = flags == FlagReset;
        entities = list;
        return true;
    }

    /// <summary>Reads a Clear frame.</summary>
    public static bool TryDecodeClear(ReadOnlySpan<byte> body, out uint[] entities)
    {
        entities = [];
        if (!TryHeader(body, out var flags, out var count) || flags != 0 || count == 0) return false;
        if (!VisualsWire.EndsAt(body, HeaderBytes + count * 4)) return false;
        var list = new uint[count];
        for (var i = 0; i < count; i++)
        {
            list[i] = BinaryPrimitives.ReadUInt32LittleEndian(body[(HeaderBytes + i * 4)..]);
            if (list[i] == 0) return false;
        }
        entities = list;
        return true;
    }

    private static bool TryHeader(ReadOnlySpan<byte> body, out byte flags, out int count)
    {
        flags = 0;
        count = 0;
        if (body.Length < HeaderBytes || body.Length > MaxMessageBytes || body[0] != Format) return false;
        flags = body[1];
        count = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
        return true;
    }
}

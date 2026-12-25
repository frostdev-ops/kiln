// SPDX-License-Identifier: MIT
// Shipped water lookups from keen::WaterWorldResource, keen::WaterChunkResource and keen::WaterChunkData (since 1.0).
// Works on both dedicated servers and game clients without loading world areas (0.5 m cell resolution, multi-layer
// vertical spans). Pure decoder is host-tested without a game. Evidence: docs/re/world-status.md §13.
using System.Buffers.Binary;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>One vertical water layer in the shipped world at a horizontal position (<see cref="WorldFinds.WaterAt"/>,
/// <see cref="WorldFinds.WaterColumnsAt"/>). Since 1.0.</summary>
/// <param name="BottomY">Bottom elevation of the water layer, in metres.</param>
/// <param name="SurfaceY">Water surface elevation, in metres.</param>
/// <param name="Depth">Thickness of the water layer (<c>SurfaceY - BottomY</c>), in metres.</param>
public readonly record struct ShippedWaterHit(double BottomY, double SurfaceY, double Depth)
{
    /// <summary>True when <paramref name="y"/> lies within this water layer (inclusive).</summary>
    public bool ContainsY(double y) => y >= BottomY && y <= SurfaceY;

    /// <summary>Short summary for logs.</summary>
    public override string ToString() => $"water y=[{BottomY:0.##}..{SurfaceY:0.##}] ({Depth:0.##} m)";
}

/// <summary>A 2D water mask over a world rectangle at a chosen resolution (<see cref="WorldFinds.ReadWaterMask"/>),
/// row-major from the north-west (matching <c>MapTerrain.ReadHeights</c>). Since 1.0.</summary>
/// <param name="Area">World rectangle sampled.</param>
/// <param name="Columns">Cells west to east.</param>
/// <param name="Rows">Cells north to south.</param>
/// <param name="SurfaceY">Highest shipped water surface height (metres) at each cell centre, or <see cref="float.NaN"/>
/// where the shipped world has no water.</param>
public sealed record ShippedWaterMask(WorldBox Area, int Columns, int Rows, float[] SurfaceY)
{
    /// <summary>True when cell (<paramref name="column"/>, <paramref name="row"/>) has shipped water.</summary>
    public bool HasWater(int column, int row)
    {
        if ((uint)column >= (uint)Columns || (uint)row >= (uint)Rows) return false;
        return float.IsFinite(SurfaceY[row * Columns + column]);
    }
}

public static partial class WorldFinds
{
    /// <summary>Maximum number of cells returned by one mask read (<see cref="ReadWaterMask"/>, <see cref="ReadCaveMask"/>).</summary>
    public const int MaxMaskCells = 4096 * 4096;

    private static int _warnedLargeWaterMask;
    private const string ModGone = "the mod that asks has unloaded";

    /// <summary>True when shipped water data (<c>WaterWorldResource</c> and <c>WaterChunkResource</c>) can be read on this
    /// machine (server or client). Any thread. Since 1.0.</summary>
    [AnyThread]
    public static bool WaterAvailable
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        get => (Known("WorldFinds.WaterAvailable") || WorldFindsUsers.Enter("WorldFinds.WaterAvailable", Assembly.GetCallingAssembly()))
               && ShippedWaterRuntime.Model(out _) is not null;
    }

    /// <summary>Why <see cref="WaterAvailable"/> is false, in plain words; empty when available. Any thread. Since 1.0.</summary>
    [AnyThread]
    public static string WaterUnavailableReason
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        get => !Known("WorldFinds.WaterUnavailableReason") && !WorldFindsUsers.Enter("WorldFinds.WaterUnavailableReason", Assembly.GetCallingAssembly()) ? ModGone
            : ShippedWaterRuntime.Model(out var why) is not null ? "" : why;
    }

    /// <summary>Checks whether <paramref name="at"/> lies inside shipped water (without loading the area). Returns the matching
    /// water layer (bottom, surface, depth in metres) or null when dry or when water data is unavailable. Any thread. Since 1.0.</summary>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static ShippedWaterHit? WaterAt(WorldPosition at) =>
        Known("WorldFinds.WaterAt") || WorldFindsUsers.Enter("WorldFinds.WaterAt", Assembly.GetCallingAssembly()) ? Water(at) : null;

    private static ShippedWaterHit? Water(WorldPosition at)
    {
        if (!double.IsFinite(at.X) || !double.IsFinite(at.Y) || !double.IsFinite(at.Z)) return null;
        var model = ShippedWaterRuntime.Model(out _);
        if (model is null) return null;
        lock (model) return model.WaterAt(at.X, at.Y, at.Z);
    }

    /// <summary>True when <paramref name="at"/> is inside water in the shipped world (without loading the area). Any thread. Since 1.0.</summary>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool InWater(WorldPosition at) =>
        (Known("WorldFinds.InWater") || WorldFindsUsers.Enter("WorldFinds.InWater", Assembly.GetCallingAssembly())) && Water(at) is not null;

    /// <summary>Every vertical water layer at horizontal position (<paramref name="x"/>, <paramref name="z"/>) in the shipped
    /// world (0 to 6 layers, lowest first), empty when dry or when water data is unavailable. Any thread. Since 1.0.</summary>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IReadOnlyList<ShippedWaterHit> WaterColumnsAt(double x, double z)
    {
        if (!Known("WorldFinds.WaterColumnsAt") && !WorldFindsUsers.Enter("WorldFinds.WaterColumnsAt", Assembly.GetCallingAssembly())) return [];
        if (!double.IsFinite(x) || !double.IsFinite(z)) return [];
        var model = ShippedWaterRuntime.Model(out _);
        if (model is null) return [];
        lock (model) return model.ColumnsAt(x, z);
    }

    /// <summary>Reads a 2D shipped water mask over <paramref name="area"/> at <paramref name="columns"/> x <paramref name="rows"/>
    /// resolution (row by row from the north-west, cell centres sampled from the 0.5 m water grid). Works on both server and
    /// client without loading areas. Returns null while water data is unavailable or a required water blob is not resident yet.
    /// Any thread (run large grids off the tick thread). Since 1.0.</summary>
    /// <exception cref="ArgumentException"><paramref name="area"/> is invalid or has zero width/depth.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="columns"/> or <paramref name="rows"/> is below 1, or
    /// total cells exceed <see cref="MaxMaskCells"/>.</exception>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static ShippedWaterMask? ReadWaterMask(WorldBox area, int columns, int rows)
    {
        if (!area.IsValid || area.Width <= 0 || area.Depth <= 0)
            throw new ArgumentException("area must be finite with positive width and depth", nameof(area));
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        var total = (long)columns * rows;
        if (total > MaxMaskCells)
            throw new ArgumentOutOfRangeException(nameof(columns), $"a mask has at most {MaxMaskCells} cells");
        if (!Known("WorldFinds.ReadWaterMask") && !WorldFindsUsers.Enter("WorldFinds.ReadWaterMask", Assembly.GetCallingAssembly())) return null;
        if (total > 1024 * 1024 && Interlocked.Exchange(ref _warnedLargeWaterMask, 1) == 0)
            QuestsInternals.Warn($"world finds: ReadWaterMask requested {columns}x{rows} ({total:N0} cells); large masks should run on a background task");
        var model = ShippedWaterRuntime.Model(out _);
        if (model is null) return null;
        var surface = new float[columns * rows];
        for (var j = 0; j < rows; j++)
        {
            lock (model)
                if (!model.MaskRow(area, columns, rows, j, surface)) return null;
        }
        return new ShippedWaterMask(area, columns, rows, surface);
    }
}

/// <summary>Decoded WaterChunkResource header (one 256 m x 256 m chunk). Pure data, host-testable.</summary>
internal sealed class WaterChunkHeader
{
    public readonly byte[] BlobHash;
    public readonly ulong[] NotEmptyMask;
    public readonly ushort[] PrefixPop;

    public WaterChunkHeader(byte[] blobHash, ulong[] notEmptyMask)
    {
        BlobHash = blobHash;
        NotEmptyMask = notEmptyMask;
        PrefixPop = new ushort[16];
        ushort acc = 0;
        for (var i = 0; i < 16; i++)
        {
            PrefixPop[i] = acc;
            acc += (ushort)BitOperations.PopCount(notEmptyMask[i]);
        }
    }

    public bool TryGetDenseSubTile(int subIdx, out int denseIdx)
    {
        var word = subIdx >> 6;
        var bit = subIdx & 63;
        var w = NotEmptyMask[word];
        if (((w >> bit) & 1UL) == 0)
        {
            denseIdx = -1;
            return false;
        }
        var lowerMask = bit == 0 ? 0UL : (1UL << bit) - 1UL;
        denseIdx = PrefixPop[word] + BitOperations.PopCount(w & lowerMask);
        return true;
    }

    public static WaterChunkHeader? Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 48) throw new InvalidDataException($"WaterChunkResource too short ({bytes.Length} B)");
        if (bytes[32] == 0) return null; // containsWater == false
        var hash = bytes.Slice(0, 16).ToArray();
        var rel = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(36, 4));
        var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(40, 4));
        if (count != 16) throw new InvalidDataException($"WaterChunkResource mask has {count} words, expected 16");
        var start = 36L + rel;
        if (start < 0 || start + 16 * 8 > bytes.Length)
            throw new InvalidDataException("WaterChunkResource mask lies outside resource");
        var mask = new ulong[16];
        for (var i = 0; i < 16; i++)
            mask[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice((int)start + i * 8, 8));
        return new WaterChunkHeader(hash, mask);
    }
}

/// <summary>Decoded WaterChunkData blob (offsets + u16 waterData stream). Pure, bounds-checked, host-testable.</summary>
internal sealed class WaterChunkBlob
{
    public readonly uint[] Offsets;
    public readonly ushort[] Data;

    public WaterChunkBlob(uint[] offsets, ushort[] data)
    {
        Offsets = offsets;
        Data = data;
    }

    public static WaterChunkBlob Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 40) throw new InvalidDataException($"WaterChunkData too short ({bytes.Length} B)");
        var (offAt, offCnt) = ReadArray(bytes, 0, 4);
        var (wdAt, wdCnt) = ReadArray(bytes, 16, 2);
        var offsets = new uint[offCnt];
        for (var i = 0; i < offCnt; i++)
            offsets[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offAt + i * 4, 4));
        var wd = new ushort[wdCnt];
        for (var i = 0; i < wdCnt; i++)
            wd[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(wdAt + i * 2, 2));
        return new WaterChunkBlob(offsets, wd);
    }

    private static (int At, int Count) ReadArray(ReadOnlySpan<byte> bytes, int fieldAt, int stride)
    {
        var rel = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(fieldAt, 4));
        var cnt = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(fieldAt + 4, 4));
        if (cnt == 0) return (0, 0);
        var start = (long)fieldAt + rel;
        if (cnt > (1u << 24) || start < 0 || start + (long)cnt * stride > bytes.Length)
            throw new InvalidDataException($"WaterChunkData array at 0x{fieldAt:x} ({cnt} x {stride} B) lies outside blob");
        return ((int)start, (int)cnt);
    }

    /// <summary>Appends vertical water layers at sub-tile <paramref name="denseIdx"/> and local 0.5 m cell (<paramref name="lx"/>, <paramref name="lz"/>).</summary>
    public void ReadCell(int denseIdx, int lx, int lz, double originY, List<ShippedWaterHit> dest)
    {
        if ((uint)denseIdx >= (uint)Offsets.Length) return;
        var pos = (int)Offsets[denseIdx];
        if ((uint)pos >= (uint)Data.Length) return;
        var mode = Data[pos++];
        if (mode > 4) return;
        var shift = 4 - mode;
        var width = 1 << mode;
        var gx = lx >> shift;
        var gz = lz >> shift;
        var idx = gz * width + gx;
        int skip;
        if (mode <= 2)
        {
            skip = idx;
        }
        else
        {
            var maskWords = mode == 3 ? 4 : 16;
            if (pos + maskWords > Data.Length) return;
            var wIdx = idx >> 4;
            var bit = idx & 15;
            if (((Data[pos + wIdx] >> bit) & 1) == 0) return;
            skip = 0;
            for (var i = 0; i < wIdx; i++) skip += BitOperations.PopCount((uint)Data[pos + i]);
            var lower = (1u << bit) - 1u;
            skip += BitOperations.PopCount((uint)(Data[pos + wIdx] & lower));
            pos += maskWords;
        }
        for (var k = 0; k < skip; k++)
        {
            if ((uint)pos >= (uint)Data.Length) return;
            var cnt = Data[pos++];
            pos += cnt * 2;
        }
        if ((uint)pos >= (uint)Data.Length) return;
        var layers = Data[pos++];
        if (pos + layers * 2 > Data.Length) return;
        for (var i = 0; i < layers; i++)
        {
            var bottomRaw = Data[pos++];
            var depthRaw = Data[pos++];
            if (depthRaw == 0) continue;
            var bottomY = originY + bottomRaw * 0.5;
            var depth = (depthRaw / 256.0) * 0.5;
            dest.Add(new ShippedWaterHit(bottomY, bottomY + depth, depth));
        }
    }
}

/// <summary>Pure shipped water reader: a chunk's header is read the first time it is asked about, its WaterChunkData blob is
/// kept in a small LRU cache. Callers lock it.</summary>
internal sealed class ShippedWaterModel
{
    public const double ChunkMetres = 256.0;
    public const int KeptChunks = 64;

    public readonly int TileCountX;
    public readonly int TileCountZ;
    public readonly double OriginX;
    public readonly double OriginY;
    public readonly double OriginZ;

    private readonly Dictionary<int, WaterChunkHeader?> _headers = [];   // null: a chunk without water
    private readonly Func<int, byte[]?> _readHeader;
    private readonly HashSet<int> _parts;
    private readonly Func<byte[], byte[]?> _readBlob;
    private readonly Dictionary<int, WaterChunkBlob> _cache = [];
    private readonly LinkedList<int> _lru = new();
    private readonly Dictionary<int, LinkedListNode<int>> _lruNodes = [];
    private readonly List<ShippedWaterHit> _scratch = new(8);

    public ShippedWaterModel(int tileCountX, int tileCountZ, double originX, double originY, double originZ,
        IEnumerable<int> parts, Func<int, byte[]?> readHeader, Func<byte[], byte[]?> readBlob)
    {
        TileCountX = tileCountX;
        TileCountZ = tileCountZ;
        OriginX = originX;
        OriginY = originY;
        OriginZ = originZ;
        _parts = [.. parts];
        _readHeader = readHeader;
        _readBlob = readBlob;
    }

    public int CachedChunkCount => _cache.Count;

    public bool TryReadColumns(double x, double z, List<ShippedWaterHit> dest)
    {
        dest.Clear();
        var rx = x - OriginX;
        var rz = z - OriginZ;
        var cx = (int)Math.Floor(rx / ChunkMetres);
        var cz = (int)Math.Floor(rz / ChunkMetres);
        if ((uint)cx >= (uint)TileCountX || (uint)cz >= (uint)TileCountZ) return true;
        var part = cz * TileCountX + cx;
        if (!_parts.Contains(part)) return true;   // no water resource for this chunk
        if (!TryGetHeader(part, out var header)) return false;
        if (header is null) return true;
        var cellX = Math.Clamp((int)Math.Floor((rx - cx * ChunkMetres) * 2.0), 0, 511);
        var cellZ = Math.Clamp((int)Math.Floor((rz - cz * ChunkMetres) * 2.0), 0, 511);
        var subIdx = (cellZ >> 4) * 32 + (cellX >> 4);
        if (!header.TryGetDenseSubTile(subIdx, out var denseIdx)) return true;
        var blob = GetBlob(part, header);
        if (blob is null) return false;
        blob.ReadCell(denseIdx, cellX & 15, cellZ & 15, OriginY, dest);
        return true;
    }

    public ShippedWaterHit? WaterAt(double x, double y, double z)
    {
        if (!TryReadColumns(x, z, _scratch)) return null;
        foreach (var h in _scratch)
            if (h.ContainsY(y)) return h;
        return null;
    }

    public IReadOnlyList<ShippedWaterHit> ColumnsAt(double x, double z)
    {
        if (!TryReadColumns(x, z, _scratch) || _scratch.Count == 0) return [];
        return [.. _scratch];
    }

    public bool MaskRow(WorldBox area, int columns, int rows, int row, float[] surface)
    {
        var cw = area.Width / columns;
        var z = area.MaxZ - (row + 0.5) * (area.Depth / rows);
        var rowStart = row * columns;
        for (var col = 0; col < columns; col++)
        {
            var x = area.MinX + (col + 0.5) * cw;
            if (!TryReadColumns(x, z, _scratch)) return false;
            if (_scratch.Count == 0)
            {
                surface[rowStart + col] = float.NaN;
            }
            else
            {
                var best = _scratch[0].SurfaceY;
                for (var k = 1; k < _scratch.Count; k++)
                    if (_scratch[k].SurfaceY > best) best = _scratch[k].SurfaceY;
                surface[rowStart + col] = (float)best;
            }
        }
        return true;
    }

    private bool TryGetHeader(int part, out WaterChunkHeader? header)
    {
        if (_headers.TryGetValue(part, out header)) return true;
        if (_readHeader(part) is not { } bytes) return false;
        try
        {
            header = _headers[part] = WaterChunkHeader.Parse(bytes);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private WaterChunkBlob? GetBlob(int part, WaterChunkHeader header)
    {
        if (_cache.TryGetValue(part, out var cached))
        {
            var node = _lruNodes[part];
            if (_lru.First != node)
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }
            return cached;
        }
        var raw = _readBlob(header.BlobHash);
        if (raw is null) return null;
        WaterChunkBlob parsed;
        try
        {
            parsed = WaterChunkBlob.Parse(raw);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        if (_cache.Count >= KeptChunks)
        {
            var oldest = _lru.Last!;
            _lru.RemoveLast();
            _lruNodes.Remove(oldest.Value);
            _cache.Remove(oldest.Value);
        }
        _cache[part] = parsed;
        _lruNodes[part] = _lru.AddFirst(part);
        return parsed;
    }
}

/// <summary>Loads keen::WaterWorldResource and keen::WaterChunkResource from kiln.assets (or a test source).</summary>
internal static class ShippedWaterRuntime
{
    public static readonly uint WaterWorldType = Fnv.Hash("keen::WaterWorldResource");
    public static readonly uint WaterChunkType = Fnv.Hash("keen::WaterChunkResource");
    private const int RetryMs = 10_000;

    internal interface ISource
    {
        bool Available { get; }
        AssetKey[] List(uint type);
        byte[]? ReadResource(AssetKey key);
        byte[]? ReadBlob(byte[] hash16);
    }

    private sealed class GameSource : ISource
    {
        public bool Available => Assets.Available;
        public AssetKey[] List(uint type) => Assets.ListResources(type);
        public byte[]? ReadResource(AssetKey key) => Assets.ReadResource(key);
        public byte[]? ReadBlob(byte[] hash16) => ResourceStore.ReadBlob(hash16);
    }

    private static readonly object Gate = new();
    private static volatile ShippedWaterModel? _model;
    private static string _why = "";
    private static long _retryAt;

    internal static ISource Source { get; set; } = new GameSource();

    /// <summary>Lets go of the data and its cached blobs (the last mod that asked unloaded). Under
    /// <see cref="WorldFindsUsers.Gate"/>; never waits for a load that is under way.</summary>
    internal static void Drop() => _model = null;

    internal static void Reset()
    {
        lock (Gate)
        {
            _model = null;
            _why = "";
            _retryAt = 0;
        }
    }

    internal static ShippedWaterModel? Model(out string why)
    {
        if (_model is { } loaded)
        {
            why = "";
            return loaded;
        }
        if (!Monitor.TryEnter(Gate))
        {
            why = "shipped water data is loading on another thread; try again in a moment";
            return null;
        }
        try
        {
            if (_model is { } m)
            {
                why = "";
                return m;
            }
            var now = Environment.TickCount64;
            if (_retryAt != 0 && now < _retryAt)
            {
                why = _why;
                return null;
            }
            var model = Load(Source, out _why);
            _retryAt = model is null ? now + RetryMs : 0;
            lock (WorldFindsUsers.Gate)
                if (WorldFindsUsers.Any) _model = model;   // else the mod it was loaded for went meanwhile
            why = _why;
            return model;
        }
        finally
        {
            Monitor.Exit(Gate);
        }
    }

    internal static ShippedWaterModel? Load(ISource source, out string why)
    {
        if (!source.Available)
        {
            why = "kiln.assets is not loaded: shipped water data cannot be read";
            return null;
        }
        try
        {
            var worlds = source.List(WaterWorldType);
            if (worlds.Length == 0)
            {
                why = "no WaterWorldResource found in the game's data";
                return null;
            }
            var chunks = source.List(WaterChunkType);
            var bestWorld = worlds.OrderByDescending(w => chunks.Count(c => c.Guid == w.Guid)).First();
            var wBytes = source.ReadResource(bestWorld);
            if (wBytes is null || wBytes.Length < 20)
            {
                why = "WaterWorldResource could not be read";
                return null;
            }
            var tileX = (int)BinaryPrimitives.ReadUInt32LittleEndian(wBytes.AsSpan(0, 4));
            var tileZ = (int)BinaryPrimitives.ReadUInt32LittleEndian(wBytes.AsSpan(4, 4));
            var ox = BinaryPrimitives.ReadInt32LittleEndian(wBytes.AsSpan(8, 4));
            var oy = BinaryPrimitives.ReadInt32LittleEndian(wBytes.AsSpan(12, 4));
            var oz = BinaryPrimitives.ReadInt32LittleEndian(wBytes.AsSpan(16, 4));
            if (tileX <= 0 || tileZ <= 0 || (long)tileX * tileZ > 65536)
            {
                why = $"WaterWorldResource has unexpected grid size {tileX}x{tileZ}";
                return null;
            }
            // the chunks are only listed here: reading all 1,600 headers at once would stall the thread that asked first
            var keys = new Dictionary<int, AssetKey>();
            foreach (var k in chunks)
                if (k.Guid == bestWorld.Guid && k.Part < (uint)(tileX * tileZ)) keys[(int)k.Part] = k;
            why = "";
            return new ShippedWaterModel(tileX, tileZ, ox, oy, oz, keys.Keys,
                part => source.ReadResource(keys[part]), source.ReadBlob);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or NotSupportedException)
        {
            why = $"shipped water data could not be parsed ({e.Message})";
            return null;
        }
    }
}

// SPDX-License-Identifier: MIT
// Shipped terrain roof and cave lookups from baked keen::VoxelWorldResource Solid tiles (since 1.0).
// Clean-room read-only port of tools/kfc/kfc/voxelworld.py and voxeltile.py. Works on both dedicated servers and game
// clients without loading world areas; reads tiles lazily through kiln.assets into a bounded LRU cache and picks the
// LOD level matching the requested resolution automatically. Evidence: docs/re/world-status.md §13.
using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Result of a terrain-roof check at a point in the shipped world (<see cref="WorldFinds.RoofAt"/>). Since 1.0.</summary>
/// <param name="UnderRoof">True when the point is in open air with solid shipped terrain directly above it (within search range).</param>
/// <param name="InSolid">True when the point itself lies inside solid shipped terrain.</param>
/// <param name="FloorY">Elevation of the highest solid terrain cell at or below the point, in metres (null when open to world bottom).</param>
/// <param name="RoofY">Elevation of the lowest solid terrain ceiling above the point, in metres (null when open to the sky).</param>
/// <param name="Headroom">Clear air distance between <see cref="FloorY"/> (or the point if no floor found) and <see cref="RoofY"/>,
/// in metres; null when there is no roof above.</param>
public readonly record struct TerrainRoofHit(bool UnderRoof, bool InSolid, double? FloorY, double? RoofY, double? Headroom)
{
    /// <summary>Short summary for logs.</summary>
    public override string ToString() => InSolid
        ? "in solid terrain"
        : UnderRoof ? $"under roof at y={RoofY:0.#} m (headroom {Headroom:0.#} m)" : "open sky";
}

/// <summary>A 2D cave / overhang mask over a world rectangle at a chosen resolution (<see cref="WorldFinds.ReadCaveMask"/>),
/// row-major from the north-west. Since 1.0.</summary>
/// <param name="Area">World rectangle sampled.</param>
/// <param name="Columns">Cells west to east.</param>
/// <param name="Rows">Cells north to south.</param>
/// <param name="CellMetres">Voxel LOD cell size used to build this mask (0.5, 1, 2, 4, 8, 16, or 32 m).</param>
/// <param name="CaveFlags">One byte per cell: 1 when the column contains an open-air cavity underneath a solid terrain roof
/// meeting the headroom and thickness thresholds, 0 otherwise.</param>
/// <param name="RoofY">Lowest cave roof elevation (metres) for each cave cell, or <see cref="float.NaN"/> where no cave was found.</param>
public sealed record ShippedCaveMask(WorldBox Area, int Columns, int Rows, double CellMetres, byte[] CaveFlags, float[] RoofY)
{
    /// <summary>True when cell (<paramref name="column"/>, <paramref name="row"/>) has a shipped cave or terrain overhang.</summary>
    public bool HasCave(int column, int row)
    {
        if ((uint)column >= (uint)Columns || (uint)row >= (uint)Rows) return false;
        return CaveFlags[row * Columns + column] != 0;
    }
}

public static partial class WorldFinds
{
    private static int _warnedLargeCaveMask;

    /// <summary>True when shipped baked terrain data (<c>VoxelWorldResource</c> Solid) can be read on this machine (server
    /// or client). Any thread. Since 1.0.</summary>
    [AnyThread]
    public static bool TerrainAvailable
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        get => (Known("WorldFinds.TerrainAvailable") || WorldFindsUsers.Enter("WorldFinds.TerrainAvailable", Assembly.GetCallingAssembly()))
               && ShippedCavesRuntime.Model(out _) is not null;
    }

    /// <summary>Why <see cref="TerrainAvailable"/> is false, in plain words; empty when available. Any thread. Since 1.0.</summary>
    [AnyThread]
    public static string TerrainUnavailableReason
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        get => !Known("WorldFinds.TerrainUnavailableReason") && !WorldFindsUsers.Enter("WorldFinds.TerrainUnavailableReason", Assembly.GetCallingAssembly()) ? ModGone
            : ShippedCavesRuntime.Model(out var why) is not null ? "" : why;
    }

    /// <summary>Checks whether <paramref name="at"/> is in open air underneath a roof of terrain in the shipped world (without
    /// loading the area; uses 1 m baked solid voxels by default). Returns null when terrain data is unavailable or the tile
    /// blob is not resident yet. Any thread. Since 1.0.</summary>
    /// <param name="at">World position to check.</param>
    /// <param name="minHeadroom">Minimum continuous air clearance (metres) needed to count as a navigable cavity rather than
    /// a 1-voxel crevice. Defaults to 2 m.</param>
    /// <param name="maxSearchHeight">Maximum vertical distance above <paramref name="at"/> to look for a solid roof, in metres.
    /// Defaults to 256 m.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="minHeadroom"/> is negative or <paramref name="maxSearchHeight"/>
    /// is not positive.</exception>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static TerrainRoofHit? RoofAt(WorldPosition at, double minHeadroom = 2.0, double maxSearchHeight = 256.0)
    {
        if (!double.IsFinite(minHeadroom) || minHeadroom < 0)
            throw new ArgumentOutOfRangeException(nameof(minHeadroom), minHeadroom, "minHeadroom must be finite and non-negative");
        if (!double.IsFinite(maxSearchHeight) || maxSearchHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxSearchHeight), maxSearchHeight, "maxSearchHeight must be finite and positive");
        if (!Known("WorldFinds.RoofAt") && !WorldFindsUsers.Enter("WorldFinds.RoofAt", Assembly.GetCallingAssembly())) return null;
        return Roof(at, minHeadroom, maxSearchHeight);
    }

    private static TerrainRoofHit? Roof(WorldPosition at, double minHeadroom, double maxSearchHeight)
    {
        if (!double.IsFinite(at.X) || !double.IsFinite(at.Y) || !double.IsFinite(at.Z)) return null;
        var model = ShippedCavesRuntime.Model(out _);
        if (model is null) return null;
        lock (model) return model.RoofAt(at.X, at.Y, at.Z, minHeadroom, maxSearchHeight);
    }

    /// <summary>True when <paramref name="at"/> is in open air under a roof of solid terrain in the shipped world (without
    /// loading the area). Any thread. Since 1.0.</summary>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool UnderTerrainRoof(WorldPosition at) =>
        (Known("WorldFinds.UnderTerrainRoof") || WorldFindsUsers.Enter("WorldFinds.UnderTerrainRoof", Assembly.GetCallingAssembly()))
        && Roof(at, 2.0, 256.0) is { UnderRoof: true };

    /// <summary>Reads a 2D cave / terrain-overhang mask over <paramref name="area"/> at <paramref name="columns"/> x
    /// <paramref name="rows"/> resolution (row by row from the north-west). Automatically selects the baked voxel LOD matching
    /// the requested cell size (0.5 m to 32 m). Works on both server and client without loading areas. Returns null while
    /// terrain data is unavailable or a required tile blob is not resident yet. Any thread (run large masks off the tick thread).
    /// Since 1.0.</summary>
    /// <param name="area">World rectangle to scan.</param>
    /// <param name="columns">Cells west to east, at least 1.</param>
    /// <param name="rows">Cells north to south, at least 1.</param>
    /// <param name="minHeadroom">Minimum vertical open-air height (metres) of a cave cavity. Defaults to 2.5 m.</param>
    /// <param name="minRoofThickness">Minimum solid terrain thickness (metres) above the cavity. Defaults to 2.0 m.</param>
    /// <exception cref="ArgumentException"><paramref name="area"/> is invalid or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="columns"/>, <paramref name="rows"/>,
    /// <paramref name="minHeadroom"/>, or <paramref name="minRoofThickness"/> is out of range.</exception>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static ShippedCaveMask? ReadCaveMask(WorldBox area, int columns, int rows,
        double minHeadroom = 2.5, double minRoofThickness = 2.0)
    {
        if (!area.IsValid || area.Width <= 0 || area.Depth <= 0)
            throw new ArgumentException("area must be finite with positive width and depth", nameof(area));
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        var total = (long)columns * rows;
        if (total > MaxMaskCells)
            throw new ArgumentOutOfRangeException(nameof(columns), $"a mask has at most {MaxMaskCells} cells");
        if (!double.IsFinite(minHeadroom) || minHeadroom <= 0)
            throw new ArgumentOutOfRangeException(nameof(minHeadroom), minHeadroom, "minHeadroom must be finite and positive");
        if (!double.IsFinite(minRoofThickness) || minRoofThickness <= 0)
            throw new ArgumentOutOfRangeException(nameof(minRoofThickness), minRoofThickness, "minRoofThickness must be finite and positive");
        if (!Known("WorldFinds.ReadCaveMask") && !WorldFindsUsers.Enter("WorldFinds.ReadCaveMask", Assembly.GetCallingAssembly())) return null;
        if (total > 262_144 && Interlocked.Exchange(ref _warnedLargeCaveMask, 1) == 0)
            QuestsInternals.Warn($"world finds: ReadCaveMask requested {columns}x{rows} ({total:N0} cells); large masks should run on a background task");
        var model = ShippedCavesRuntime.Model(out _);
        if (model is null) return null;
        var cellRequest = Math.Max(area.Width / columns, area.Depth / rows);
        var level = model.ChooseLevel(cellRequest);
        var flags = new byte[columns * rows];
        var roofs = new float[columns * rows];
        for (var j = 0; j < rows; j++)
        {
            lock (model)
                if (!model.MaskRow(area, columns, rows, j, level, minHeadroom, minRoofThickness, flags, roofs)) return null;
        }
        return new ShippedCaveMask(area, columns, rows, model.Levels[level].CellMetres, flags, roofs);
    }
}

/// <summary>Clean-room read-only decoder for baked VoxelWorld tile blobs (tools/kfc/kfc/voxeltile.py). Pure, bounds-checked.</summary>
internal static class VoxelTileDecoder
{
    public const int BlockEdge = 8;
    public const int BlockCells = 512;
    public const int MaxBlockBytes = 1023;
    public const int MaxColumnRun = 2047;

    /// <summary>Extracts a single vertical column of solid flags (1 = solid cell, 0 = air) at tile-local cell (<paramref name="localX"/>, <paramref name="localZ"/>).</summary>
    /// <returns>Number of cells written into <paramref name="solid"/> (up to <c>height * 8</c>; everything above is air).</returns>
    public static int DecodeCellColumn(ReadOnlySpan<byte> tile, int localX, int localZ, ref byte[] solid)
    {
        if (tile.Length < 2) throw new InvalidDataException("voxel tile too short");
        int blocksX = tile[0], blocksZ = tile[1];
        if (blocksX == 0 || blocksZ == 0) throw new InvalidDataException("voxel tile has zero dimensions");
        var bx = localX >> 3;
        var bz = localZ >> 3;
        if ((uint)bx >= (uint)blocksX || (uint)bz >= (uint)blocksZ) return 0;
        var totalCols = blocksX * blocksZ;
        var payloadStart = 2 + 3 * totalCols;
        if (payloadStart > tile.Length) throw new InvalidDataException("voxel tile offset table truncated");
        var colIdx = bz * blocksX + bx;
        var colStart = payloadStart + ReadU24(tile, 2 + colIdx * 3);
        var colEnd = colIdx + 1 < totalCols ? payloadStart + ReadU24(tile, 2 + (colIdx + 1) * 3) : tile.Length;
        if (colStart < payloadStart || colEnd < colStart || colEnd > tile.Length)
            throw new InvalidDataException($"voxel tile column {colIdx} out of bounds");

        var col = tile.Slice(colStart, colEnd - colStart);
        if (col.Length < 4) throw new InvalidDataException("voxel column header truncated");
        int height = BinaryPrimitives.ReadUInt16LittleEndian(col);
        int ctrlBytes = BinaryPrimitives.ReadUInt16LittleEndian(col.Slice(2, 2));
        if (4 + ctrlBytes > col.Length) throw new InvalidDataException("voxel column controls truncated");
        var totalCells = height * BlockEdge;
        if (solid.Length < totalCells) solid = new byte[Math.Max(totalCells, 256)];

        var lx = localX & 7;
        var lz = localZ & 7;
        var bits = new BitReader(col, 4, 4 + ctrlBytes);
        var at = 4 + ctrlBytes;
        var doneBlocks = 0;
        byte lastMat = 0;
        byte lastFill = 0;
        Span<byte> mats = stackalloc byte[BlockCells];
        Span<byte> fills = stackalloc byte[BlockCells];

        while (doneBlocks < height)
        {
            var count = bits.Gamma(MaxColumnRun);
            if (doneBlocks + count > height) throw new InvalidDataException("voxel column runs exceed height");
            if (bits.Bit() == 0)
            {
                if (bits.Bit() != 0)
                {
                    var hasFill = bits.Bit() != 0;
                    if (at + 1 + (hasFill ? 1 : 0) > col.Length)
                        throw new InvalidDataException("voxel column uniform value truncated");
                    lastMat = col[at++];
                    lastFill = hasFill ? col[at++] : (lastMat != 0 ? (byte)255 : (byte)0);
                }
                var isSolid = IsSolid(lastMat, lastFill) ? (byte)1 : (byte)0;
                solid.AsSpan(doneBlocks * BlockEdge, count * BlockEdge).Fill(isSolid);
                doneBlocks += count;
            }
            else
            {
                for (var b = 0; b < count; b++)
                {
                    var size = bits.Get(10);
                    if (size == 0 || size > MaxBlockBytes || at + size > col.Length)
                        throw new InvalidDataException("voxel column compressed block out of bounds");
                    DecodeBlock(col.Slice(at, size), mats, fills);
                    at += size;
                    var yBase = (doneBlocks + b) * BlockEdge;
                    for (var ly = 0; ly < BlockEdge; ly++)
                    {
                        var ci = (lz << 6) | (ly << 3) | lx;
                        solid[yBase + ly] = IsSolid(mats[ci], fills[ci]) ? (byte)1 : (byte)0;
                    }
                }
                doneBlocks += count;
            }
        }
        return totalCells;
    }

    internal static bool IsSolid(byte material, byte fill) => material != 0 && fill >= 128;

    private static int ReadU24(ReadOnlySpan<byte> b, int at) => b[at] | (b[at + 1] << 8) | (b[at + 2] << 16);

    internal static void DecodeBlock(ReadOnlySpan<byte> data, Span<byte> mats, Span<byte> fills)
    {
        var n = data.Length;
        if (n == 0 || n > MaxBlockBytes) throw new InvalidDataException($"voxel block bad size {n}");
        var r = new BitReader(data, 0, n);
        var tail = n;
        int i = 0;
        byte prev = 0, older = 0;
        while (i < BlockCells)
        {
            byte m;
            if (r.Bit() != 0)
            {
                if (--tail < 0) throw new InvalidDataException("voxel block material literals past front");
                m = data[tail];
            }
            else
            {
                m = older;
            }
            var c = r.Gamma(BlockCells);
            if (i + c > BlockCells) throw new InvalidDataException("voxel block material runs past 512");
            mats.Slice(i, c).Fill(m);
            i += c;
            older = prev;
            prev = m;
        }
        i = 0;
        byte bf = 0;
        while (i < BlockCells)
        {
            var m = mats[i];
            byte f;
            int c;
            if (r.Bit() != 0)
            {
                if (--tail < 0) throw new InvalidDataException("voxel block fill literals past front");
                f = data[tail];
                if (m >= 128) bf = f;
                c = (m < 128 && f > 0 && f < 255) ? 1 : r.Gamma(BlockCells);
            }
            else
            {
                f = m == 0 ? (byte)0 : (m < 128 ? (byte)255 : bf);
                c = r.Gamma(BlockCells);
            }
            if (i + c > BlockCells) throw new InvalidDataException("voxel block fill runs past 512");
            fills.Slice(i, c).Fill(f);
            i += c;
        }
        if (r.Overrun || r.BytesUsed != tail)
            throw new InvalidDataException("voxel block bitstream and literals misaligned");
    }

    private ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _d;
        private readonly int _start, _end;
        private int _p, _n, _used;
        private ulong _acc;

        public BitReader(ReadOnlySpan<byte> d, int start, int end)
        {
            _d = d;
            _start = start;
            _p = start;
            _end = end;
            _acc = 0;
            _n = 0;
            _used = 0;
        }

        private void Fill(int want)
        {
            while (_n < want)
            {
                if (_p < _end)
                {
                    _acc |= (ulong)_d[_p++] << _n;
                    _n += 8;
                }
                else
                {
                    _n += 8;
                }
            }
        }

        public int Bit()
        {
            if (_n < 1) Fill(1);
            var v = (int)(_acc & 1UL);
            _acc >>= 1;
            _n--;
            _used++;
            return v;
        }

        public int Get(int k)
        {
            if (_n < k) Fill(k);
            var v = (int)(_acc & ((1UL << k) - 1UL));
            _acc >>= k;
            _n -= k;
            _used += k;
            return v;
        }

        public int Gamma(int limit)
        {
            if (_n < 40) Fill(40);
            var acc = _acc;
            var v = 1;
            var used = 1;
            while ((acc & 1UL) != 0)
            {
                v = (v << 1) | (int)((acc >> 1) & 1UL);
                acc >>= 2;
                used += 2;
                if (v > limit) throw new InvalidDataException($"voxel gamma exceeded {limit}");
            }
            _acc = acc >> 1;
            _n -= used;
            _used += used;
            return v;
        }

        public bool Overrun => _used > 8 * (_end - _start);
        public int BytesUsed => (_used + 7) >> 3;
    }
}

/// <summary>One LOD level of a baked VoxelWorldResource.</summary>
internal sealed class VoxelWorldLevel
{
    public readonly int Index;
    public readonly double CellMetres;
    public readonly int TileSizeX, TileSizeZ;
    public readonly int TileCountX, TileCountZ;
    public readonly int CellsX, CellsY, CellsZ;
    public readonly byte[][] TileHashes;

    public VoxelWorldLevel(int index, int tileSizeX, int tileSizeZ, int tileCountX, int tileCountZ,
        int cellsX, int cellsY, int cellsZ, byte[][] tileHashes)
    {
        Index = index;
        CellMetres = 0.5 * (1 << (6 - index));
        TileSizeX = tileSizeX;
        TileSizeZ = tileSizeZ;
        TileCountX = tileCountX;
        TileCountZ = tileCountZ;
        CellsX = cellsX;
        CellsY = cellsY;
        CellsZ = cellsZ;
        TileHashes = tileHashes;
    }
}

/// <summary>Pure baked-voxel terrain roof and cave query model with bounded LRU tile cache. Callers lock it.</summary>
internal sealed class VoxelWorldModel
{
    public const int HeaderSize = 4360;
    public const int LevelCount = 7;
    // The game does not reflect VoxelWorldResource; Parse refuses a file whose tile counts or bounds do not fit these.
    // kiln-game-value: kept: the shipped file's layout (docs/re/world-status.md 13; reviewed in the world finds lane)
    public const int LevelsAt = 0x1040;
    // kiln-game-value: kept: the shipped file's layout (docs/re/world-status.md 13; reviewed in the world finds lane)
    public const int LevelStride = 24;
    public const int RefSize = 32;
    public const int KeptTiles = 64;   // a row of the largest mask crosses some 40 tiles

    public readonly double OriginX, OriginY, OriginZ;
    public readonly VoxelWorldLevel[] Levels;

    private readonly Func<byte[], byte[]?> _readBlob;
    private readonly Dictionary<(int Level, int Tile), byte[]> _cache = [];
    private readonly LinkedList<(int Level, int Tile)> _lru = new();
    private readonly Dictionary<(int Level, int Tile), LinkedListNode<(int Level, int Tile)>> _lruNodes = [];
    private byte[] _colScratch = new byte[512];

    public VoxelWorldModel(double originX, double originY, double originZ, VoxelWorldLevel[] levels, Func<byte[], byte[]?> readBlob)
    {
        OriginX = originX;
        OriginY = originY;
        OriginZ = originZ;
        Levels = levels;
        _readBlob = readBlob;
    }

    public int CachedTileCount => _cache.Count;

    /// <summary>Picks the coarsest LOD whose cell size is &lt;= requested resolution (clamped to available levels).</summary>
    public int ChooseLevel(double requestedCellMetres)
    {
        var best = Levels.Length - 1;
        for (var i = 0; i < Levels.Length; i++)
        {
            if (Levels[i].CellMetres <= requestedCellMetres * 1.01)
            {
                best = i;
                break;
            }
        }
        return best;
    }

    public static VoxelWorldModel Parse(ReadOnlySpan<byte> raw, Func<byte[], byte[]?> readBlob)
    {
        if (raw.Length < HeaderSize) throw new InvalidDataException($"VoxelWorldResource too short ({raw.Length} B)");
        var sizeX = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(4, 4));
        var sizeY = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(8, 4));
        var sizeZ = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(12, 4));
        var ox = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(0x10, 4));
        var oy = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(0x14, 4));
        var oz = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(0x18, 4));
        var levels = new VoxelWorldLevel[LevelCount];
        for (var li = 0; li < LevelCount; li++)
        {
            var at = LevelsAt + LevelStride * li;
            var tsx = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(at, 4));
            var tsz = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(at + 4, 4));
            var tcx = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(at + 8, 4));
            var tcz = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(at + 12, 4));
            var rel = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(at + 16, 4));
            var cnt = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(at + 20, 4));
            var first = at + 16 + rel;
            if (cnt != tcx * tcz || first < HeaderSize || first + cnt * RefSize > raw.Length)
                throw new InvalidDataException($"VoxelWorldResource level {li} tile array invalid");
            var cellsX = sizeX * (1 << li) / 32;
            var cellsY = sizeY * (1 << li) / 32;
            var cellsZ = sizeZ * (1 << li) / 32;
            var hashes = new byte[cnt][];
            for (var i = 0; i < cnt; i++)
                hashes[i] = raw.Slice(first + i * RefSize, 16).ToArray();
            levels[li] = new VoxelWorldLevel(li, tsx, tsz, tcx, tcz, cellsX, cellsY, cellsZ, hashes);
        }
        return new VoxelWorldModel(ox, oy, oz, levels, readBlob);
    }

    /// <summary>Checks whether (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>) lies in open air beneath
    /// solid terrain (uses L5 1 m cells when available, else the finest level).</summary>
    public TerrainRoofHit? RoofAt(double x, double y, double z, double minHeadroom, double maxSearchHeight)
    {
        var levelIndex = Levels.Length > 5 ? 5 : Levels.Length - 1;
        var lv = Levels[levelIndex];
        var cm = lv.CellMetres;
        var cx = (int)Math.Floor((x - OriginX) / cm);
        var cz = (int)Math.Floor((z - OriginZ) / cm);
        if ((uint)cx >= (uint)lv.CellsX || (uint)cz >= (uint)lv.CellsZ)
            return new TerrainRoofHit(false, false, null, null, null);
        if (!TryDecodeColumn(lv, cx, cz, out var heightCells)) return null;
        var cell = Math.Floor((y - OriginY) / cm);
        if (cell < 0) return new TerrainRoofHit(false, false, null, null, null);
        var cy = (int)Math.Min(cell, heightCells);   // any height above the column is the same open sky
        if (cy < heightCells && _colScratch[cy] != 0)
            return new TerrainRoofHit(false, true, OriginY + (cy + 1) * cm, null, null);

        // Find floor below cy
        double? floorY = null;
        for (var k = Math.Min(cy - 1, heightCells - 1); k >= 0; k--)
        {
            if (_colScratch[k] != 0)
            {
                floorY = OriginY + (k + 1) * cm;
                break;
            }
        }
        // Find roof above cy within maxSearchHeight
        var maxYCell = (int)Math.Min(heightCells - 1, cy + Math.Ceiling(maxSearchHeight / cm));
        double? roofY = null;
        for (var k = cy + 1; k <= maxYCell; k++)
        {
            if (_colScratch[k] != 0)
            {
                roofY = OriginY + k * cm;
                break;
            }
        }
        if (roofY is null) return new TerrainRoofHit(false, false, floorY, null, null);
        var baseElevation = floorY ?? y;
        var headroom = Math.Max(0.0, roofY.Value - baseElevation);
        return new TerrainRoofHit(headroom >= minHeadroom, false, floorY, roofY, headroom);
    }

    public bool MaskRow(WorldBox area, int columns, int rows, int row, int levelIndex,
        double minHeadroom, double minRoofThickness, byte[] flags, float[] roofs)
    {
        var lv = Levels[levelIndex];
        var cm = lv.CellMetres;
        var needAir = Math.Max(1, (int)Math.Ceiling(minHeadroom / cm));
        var needRoof = Math.Max(1, (int)Math.Ceiling(minRoofThickness / cm));
        var cw = area.Width / columns;
        var z = area.MaxZ - (row + 0.5) * (area.Depth / rows);
        var cz = (int)Math.Floor((z - OriginZ) / cm);
        var rowStart = row * columns;
        if ((uint)cz >= (uint)lv.CellsZ)
        {
            Array.Fill(roofs, float.NaN, rowStart, columns);
            return true;
        }
        for (var col = 0; col < columns; col++)
        {
            var x = area.MinX + (col + 0.5) * cw;
            var cx = (int)Math.Floor((x - OriginX) / cm);
            if ((uint)cx >= (uint)lv.CellsX)
            {
                roofs[rowStart + col] = float.NaN;
                continue;
            }
            if (!TryDecodeColumn(lv, cx, cz, out var heightCells)) return false;
            if (FindCaveInColumn(_colScratch, heightCells, needAir, needRoof, out var roofCell))
            {
                flags[rowStart + col] = 1;
                roofs[rowStart + col] = (float)(OriginY + roofCell * cm);
            }
            else
            {
                flags[rowStart + col] = 0;
                roofs[rowStart + col] = float.NaN;
            }
        }
        return true;
    }

    /// <summary>Scans a vertical column bottom-to-top for an open-air run of at least <paramref name="needAir"/> cells
    /// beneath a solid roof run of at least <paramref name="needRoof"/> cells (above a floor or world bottom).</summary>
    internal static bool FindCaveInColumn(byte[] solid, int heightCells, int needAir, int needRoof, out int roofCell)
    {
        roofCell = -1;
        var y = 0;
        while (y < heightCells)
        {
            // Skip solid floor
            while (y < heightCells && solid[y] != 0) y++;
            if (y >= heightCells) break;
            var airStart = y;
            while (y < heightCells && solid[y] == 0) y++;
            var airLen = y - airStart;
            if (y >= heightCells) break; // open sky above
            var roofStart = y;
            while (y < heightCells && solid[y] != 0) y++;
            var roofLen = y - roofStart;
            if (airLen >= needAir && roofLen >= needRoof)
            {
                roofCell = roofStart;
                return true;
            }
        }
        return false;
    }

    private bool TryDecodeColumn(VoxelWorldLevel lv, int cx, int cz, out int heightCells)
    {
        var tx = cx / lv.TileSizeX;
        var tz = cz / lv.TileSizeZ;
        var tileIdx = tz * lv.TileCountX + tx;
        var tile = GetTile(lv, tileIdx);
        if (tile is null)
        {
            heightCells = 0;
            return false;
        }
        try
        {
            heightCells = VoxelTileDecoder.DecodeCellColumn(tile, cx - tx * lv.TileSizeX, cz - tz * lv.TileSizeZ, ref _colScratch);
            return true;
        }
        catch (InvalidDataException)
        {
            heightCells = 0;
            return false;
        }
    }

    private byte[]? GetTile(VoxelWorldLevel lv, int tileIdx)
    {
        var key = (lv.Index, tileIdx);
        if (_cache.TryGetValue(key, out var cached))
        {
            var node = _lruNodes[key];
            if (_lru.First != node)
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }
            return cached;
        }
        var raw = _readBlob(lv.TileHashes[tileIdx]);
        if (raw is null) return null;
        if (_cache.Count >= KeptTiles)
        {
            var oldest = _lru.Last!;
            _lru.RemoveLast();
            _lruNodes.Remove(oldest.Value);
            _cache.Remove(oldest.Value);
        }
        _cache[key] = raw;
        _lruNodes[key] = _lru.AddFirst(key);
        return raw;
    }
}

/// <summary>Loads keen::VoxelWorldResource Solid (part 0) from kiln.assets (or a test source).</summary>
internal static class ShippedCavesRuntime
{
    public static readonly uint VoxelWorldType = Fnv.Hash("keen::VoxelWorldResource");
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
    private static volatile VoxelWorldModel? _model;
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

    internal static VoxelWorldModel? Model(out string why)
    {
        if (_model is { } loaded)
        {
            why = "";
            return loaded;
        }
        if (!Monitor.TryEnter(Gate))
        {
            why = "shipped terrain data is loading on another thread; try again in a moment";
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

    internal static VoxelWorldModel? Load(ISource source, out string why)
    {
        if (!source.Available)
        {
            why = "kiln.assets is not loaded: shipped terrain data cannot be read";
            return null;
        }
        try
        {
            var keys = source.List(VoxelWorldType);
            byte[]? bestBytes = null;
            var bestSize = 0L;
            foreach (var k in keys)
            {
                if (k.Part != 0) continue; // part 0 = Solid ground
                var bytes = source.ReadResource(k);
                if (bytes is null || bytes.Length < VoxelWorldModel.HeaderSize || bytes[0] != 0) continue;
                var sx = (long)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
                var sz = (long)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12, 4));
                if (sx * sz > bestSize)
                {
                    bestSize = sx * sz;
                    bestBytes = bytes;
                }
            }
            if (bestBytes is null)
            {
                why = "no solid VoxelWorldResource found in the game's data";
                return null;
            }
            why = "";
            return VoxelWorldModel.Parse(bestBytes, source.ReadBlob);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or NotSupportedException)
        {
            why = $"shipped terrain data could not be parsed ({e.Message})";
            return null;
        }
    }
}

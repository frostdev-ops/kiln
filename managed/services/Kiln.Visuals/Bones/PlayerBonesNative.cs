// SPDX-License-Identifier: MIT
// Native interop for kiln.internal.bone_layer v1 (native/core/abi/services/kiln_bone_layer.h): the sink for the player
// character's own bones. It reads the cooked clips and hands them over, passes on what each character plays, which bones
// code turns and how long and thick each bone is, and reads where a bone is. bone_layer.cpp draws it.
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

internal sealed unsafe class PlayerBonesNative : IBoneSink, IProportionSink
{
    public const string Service = "kiln.internal.bone_layer";
    public const uint Version = 1;
    public const int Ok = 0;
    internal const int MaxFiles = 1024, MaxPlaying = 32, MaxTurns = 1024;
    internal const long MaxFileBytes = 32 * 1024 * 1024;

    /// <summary>The joints of the player character's skeleton.</summary>
    internal const int Joints = 102;

    /// <summary>KilnBoneClipFile (24 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FileRow
    {
        public uint Clip, Set;
        public byte* Bytes;
        public ulong Size;
    }

    /// <summary>KilnBoneClipRow (48 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ClipRow
    {
        public uint Clip;
        public int Order;
        public float Weight, Speed, Place, FadeIn, FadeOut;
        public uint Reserved;
        public long StartMs, EndMs;
    }

    /// <summary>KilnBoneTurnRow (56 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TurnRow
    {
        public uint Set;
        public ushort Joint, Flags;
        public int Order;
        public float Weight;
        public Quaternion Turn;
        public Vector3 Offset, Scale;
    }

    /// <summary>KilnBoneSizeRow (12 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SizeRow
    {
        public ushort Joint, Reserved;
        public float Length, Thickness;
    }

    /// <summary>KilnBoneDrawn (80 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DrawnRow
    {
        public double X, Y, Z;
        public Quaternion Rotation;
        public Vector3 LocalPosition;
        public Quaternion LocalRotation;
        public Vector3 LocalScale;
    }

    /// <summary>KilnBoneLayerApi v1 (56 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, FileRow*, uint, uint, int> Clips;
        public delegate* unmanaged[Cdecl]<ulong, uint, ClipRow*, uint, uint, int> Playing;
        public delegate* unmanaged[Cdecl]<ulong, uint, TurnRow*, uint, uint, int> Turns;
        public delegate* unmanaged[Cdecl]<uint, uint, DrawnRow*, int> Drawn;
        public delegate* unmanaged[Cdecl]<ulong, uint, SizeRow*, uint, uint, int> Proportions;
        public delegate* unmanaged[Cdecl]<void*, int> Status;
    }

    private static readonly PlayerBonesNative Instance = new(null);
    private readonly Table* _given;  // tests give their own
    private Table* _found;
    private bool _looked;
    private readonly object _gate = new();
    private ulong _owner;
    private IReadOnlyList<BoneClipFile> _clips = [];

    static PlayerBonesNative() => ServiceCaps.WhenFound(Service, () => Instance.Found());

    internal PlayerBonesNative(Table* table) => _given = table;

    /// <summary>Called as kiln.visuals starts: from here on the player's bones and proportions go to native. A dedicated
    /// server draws nothing.</summary>
    internal static void EnsureStarted()
    {
        if (Client.Available && !Client.IsClient) return;
        BoneSinks.Player = Instance;
        BoneSinks.Proportions = Instance;
    }

    private Table* T
    {
        get
        {
            if (_given != null) return _given;
            if (!_looked)
            {
                var t = Services.Get<Table>(Service, Version);
                _found = t != null && t->Header.Version >= Version && t->Header.Size >= (uint)sizeof(Table) ? t : null;
                _looked = true;
            }
            return _found;
        }
    }

    private ulong Owner => _owner != 0 ? _owner : _owner = Backend.Current.OwnerCreate("kiln.visuals.player_bones");

    // The service's table came after the first look: the clips given meanwhile are given now.
    private void Found()
    {
        lock (_gate)
        {
            _looked = false;
            SendClips();
        }
    }

    // bone sets are a mod's own bones: the other sink's
    public void Sets(IReadOnlyList<BoneSetFile> sets)
    {
    }

    public void Clips(IReadOnlyList<BoneClipFile> clips)
    {
        lock (_gate)
        {
            _clips = clips;
            SendClips();
        }
    }

    public void Playing(uint entity, IReadOnlyList<BoneClipRow> rows)
    {
        var t = T;
        if (t == null || entity == 0) return;
        // more than native takes: the highest orders lie on top, so they are the ones kept
        var kept = rows.Count <= MaxPlaying ? rows : [.. rows.OrderBy(r => r.Order).Skip(rows.Count - MaxPlaying)];
        var native = new ClipRow[kept.Count];
        for (var i = 0; i < native.Length; i++)
        {
            var r = kept[i];
            native[i] = new ClipRow
            {
                Clip = r.Clip, Order = r.Order, Weight = r.Weight, Speed = r.Speed, Place = r.Place, FadeIn = r.FadeIn,
                FadeOut = r.FadeOut, StartMs = r.StartMs, EndMs = r.EndMs,
            };
        }
        fixed (ClipRow* p = native) t->Playing(Owner, entity, p, (uint)native.Length, (uint)sizeof(ClipRow));
    }

    public void Turns(uint entity, IReadOnlyList<BoneTurnRow> rows)
    {
        var t = T;
        if (t == null || entity == 0) return;
        // other sets are a mod's own bones, which the other sink turns
        var kept = rows.Where(r => r.Set == 0 && r.Joint < Joints).OrderBy(r => r.Order).ToList();
        var from = Math.Max(0, kept.Count - MaxTurns);
        var native = new TurnRow[kept.Count - from];
        for (var i = 0; i < native.Length; i++)
        {
            var r = kept[from + i];
            native[i] = new TurnRow
            {
                Joint = r.Joint, Flags = r.Flags, Order = r.Order, Weight = r.Weight, Turn = r.Turn, Offset = r.Offset,
                Scale = r.Scale,
            };
        }
        fixed (TurnRow* p = native) t->Turns(Owner, entity, p, (uint)native.Length, (uint)sizeof(TurnRow));
    }

    public bool Drawn(uint entity, uint set, uint joint, out BoneDrawnRow bone)
    {
        bone = default;
        var t = T;
        if (t == null || entity == 0 || set != 0 || joint >= Joints) return false;
        var row = default(DrawnRow);
        if (t->Drawn(entity, joint, &row) != Ok) return false;
        bone = new BoneDrawnRow(new WorldPosition(row.X, row.Y, row.Z), row.Rotation, row.LocalPosition, row.LocalRotation,
            row.LocalScale);
        return true;
    }

    public void Proportions(uint entity, IReadOnlyList<BoneSizeRow> rows)
    {
        var t = T;
        if (t == null || entity == 0) return;
        // native takes a list whole or not at all: a row it would refuse is left out here
        var native = rows.Where(r => r.Joint > 0 && r.Joint < Joints && r.Length > 0 && float.IsFinite(r.Length)
                                     && r.Thickness > 0 && float.IsFinite(r.Thickness))
            .Select(r => new SizeRow { Joint = r.Joint, Length = r.Length, Thickness = r.Thickness }).ToArray();
        fixed (SizeRow* p = native) t->Proportions(Owner, entity, p, (uint)native.Length, (uint)sizeof(SizeRow));
    }

    // Native leaves out a file that is no clip and says so; the ones that can't be read are left out here.
    private void SendClips()
    {
        var t = T;
        if (t == null) return;
        var read = new List<(BoneClipFile File, byte[] Bytes)>();
        foreach (var file in _clips)
        {
            if (file.Clip == 0 || read.Count >= MaxFiles) Warn($"{file.Path} is left out: no number, or more than {MaxFiles} files");
            else if (ReadFile(file.Path) is { } bytes) read.Add((file, bytes));
        }
        var pins = new GCHandle[read.Count];
        var rows = new FileRow[read.Count];
        try
        {
            for (var i = 0; i < read.Count; i++)
            {
                pins[i] = GCHandle.Alloc(read[i].Bytes, GCHandleType.Pinned);
                rows[i] = new FileRow
                {
                    Clip = read[i].File.Clip, Set = read[i].File.Set, Bytes = (byte*)pins[i].AddrOfPinnedObject(),
                    Size = (ulong)read[i].Bytes.Length,
                };
            }
            fixed (FileRow* p = rows) t->Clips(Owner, p, (uint)rows.Length, (uint)sizeof(FileRow));
        }
        finally
        {
            foreach (var pin in pins)
                if (pin.IsAllocated) pin.Free();
        }
    }

    // The files come from mods: one that is empty, too big or unreadable is left out and said.
    private static byte[]? ReadFile(string path)
    {
        try
        {
            var length = new FileInfo(path).Length;
            if (length is > 0 and <= MaxFileBytes) return File.ReadAllBytes(path);
            Warn($"{path} is left out: it is empty or bigger than {MaxFileBytes >> 20} MiB");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Warn($"{path} can't be read: {e.Message}");
        }
        return null;
    }

    private static void Warn(string text) => Backend.Current.Log(0, LogLevel.Warn, "visuals: bones: " + text);
}

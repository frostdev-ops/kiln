// SPDX-License-Identifier: MIT
// Native interop for kiln.internal.own_bones v1 (native/core/abi/services/kiln_own_bones.h): the sink for the bones of
// mods' own sets. It reads the cooked files and hands them over, passes on what each character plays and which bones code
// turns, and reads where a bone is. own_pose.cpp makes and fills the poses.
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal sealed unsafe class OwnBonesNative : IBoneSink
{
    public const string Service = "kiln.internal.own_bones";
    public const uint Version = 1;
    public const int Ok = 0;
    private const int InvalidArgument = 1;
    internal const long MaxFileBytes = 32 * 1024 * 1024;

    /// <summary>The player character's skeleton (ModelHierarchyResource), 102 joints.</summary>
    private static readonly Guid PlayerSkeleton = new("87b29df6-6518-43ef-9298-e3f85a6204b9");
    private const int PlayerJoints = 102;

    /// <summary>KilnOwnBonesFile (32 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FileRow
    {
        public uint Number;
        public uint Size;
        public byte* Bytes;
        public byte* Name;  // UTF-8, for the log
        public ulong NameLength;
    }

    /// <summary>KilnOwnBonesClip (48 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ClipRow
    {
        public uint Clip;
        public int Order;
        public float Weight, Speed, Place, FadeIn, FadeOut;
        public uint Reserved;
        public long StartMs, EndMs;
    }

    /// <summary>KilnOwnBonesTurn (56 B).</summary>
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

    /// <summary>KilnOwnBonesDrawn (88 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DrawnRow
    {
        public uint Size, Reserved;
        public double X, Y, Z;
        public Quaternion Rotation;
        public Vector3 LocalPosition;
        public Quaternion LocalRotation;
        public Vector3 LocalScale;
    }

    /// <summary>KilnOwnBonesApi v1 (72 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, FileRow*, uint, uint, int> SetSets;
        public delegate* unmanaged[Cdecl]<ulong, FileRow*, uint, uint, int> SetClips;
        public delegate* unmanaged[Cdecl]<ulong, ushort*, uint, int> SetPlayerSkeleton;
        public delegate* unmanaged[Cdecl]<ulong, uint, ClipRow*, uint, uint, int> SetPlaying;
        public delegate* unmanaged[Cdecl]<ulong, uint, TurnRow*, uint, uint, int> SetTurns;
        public delegate* unmanaged[Cdecl]<uint, uint, uint, DrawnRow*, int> Drawn;
        public delegate* unmanaged[Cdecl]<ulong, int> ClearOwner;
        public delegate* unmanaged[Cdecl]<void*, int> Status;
    }

    private static readonly OwnBonesNative Instance = new(null);
    private readonly Table* _given;  // tests give their own
    private Table* _found;
    private bool _looked;
    private readonly object _gate = new();
    private ulong _owner;
    private IReadOnlyList<BoneSetFile> _sets = [];
    private IReadOnlyList<BoneClipFile> _clips = [];
    private bool _skeletonSent;

    static OwnBonesNative() => ServiceCaps.WhenFound(Service, () => Instance.Found());

    internal OwnBonesNative(Table* table) => _given = table;

    /// <summary>Called as kiln.visuals starts: from here on the bones of mods' sets go to native. A dedicated server
    /// poses nothing.</summary>
    internal static void EnsureStarted()
    {
        if (Client.Available && !Client.IsClient) return;
        BoneSinks.Own = Instance;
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

    private ulong Owner => _owner != 0 ? _owner : _owner = Backend.Current.OwnerCreate("kiln.visuals.bones");

    // The service's table came after the first look: what was given meanwhile is given now.
    private void Found()
    {
        lock (_gate)
        {
            _looked = false;
            _skeletonSent = false;
            SendSkeleton();
            SendSets();
            SendClips();
        }
    }

    public void Sets(IReadOnlyList<BoneSetFile> sets)
    {
        lock (_gate)
        {
            _sets = sets;
            SendSkeleton();
            SendSets();
        }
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
        var native = new ClipRow[rows.Count];
        for (var i = 0; i < native.Length; i++)
        {
            var r = rows[i];
            native[i] = new ClipRow
            {
                Clip = r.Clip, Order = r.Order, Weight = r.Weight, Speed = r.Speed, Place = r.Place, FadeIn = r.FadeIn,
                FadeOut = r.FadeOut, StartMs = r.StartMs, EndMs = r.EndMs,
            };
        }
        fixed (ClipRow* p = native)
            if (t->SetPlaying(Owner, entity, p, (uint)native.Length, (uint)sizeof(ClipRow)) == InvalidArgument)
                Refused("clips", entity, rows.Select(r => BoneCatalog.FindClip(r.Clip)?.Full ?? $"number {r.Clip}"));
    }

    public void Turns(uint entity, IReadOnlyList<BoneTurnRow> rows)
    {
        var t = T;
        if (t == null || entity == 0) return;
        // set 0: the player's own bones, which the other sink turns
        var kept = rows.Where(r => r.Set != 0).OrderBy(r => r.Order).ToList();
        var native = new TurnRow[kept.Count];
        for (var i = 0; i < native.Length; i++)
        {
            var r = kept[i];
            native[i] = new TurnRow
            {
                Set = r.Set, Joint = r.Joint, Flags = r.Flags, Order = r.Order, Weight = r.Weight, Turn = r.Turn,
                Offset = r.Offset, Scale = r.Scale,
            };
        }
        fixed (TurnRow* p = native)
            if (t->SetTurns(Owner, entity, p, (uint)native.Length, (uint)sizeof(TurnRow)) == InvalidArgument)
                Refused("turned bones", entity, kept.Select(r => $"{BoneCatalog.FindSet(r.Set)?.Full ?? $"number {r.Set}"} bone {r.Joint}"));
    }

    public bool Drawn(uint entity, uint set, uint joint, out BoneDrawnRow bone)
    {
        bone = default;
        var t = T;
        if (t == null || entity == 0 || set == 0) return false;
        if (!_skeletonSent)
            lock (_gate) SendSkeleton();
        var row = new DrawnRow { Size = (uint)sizeof(DrawnRow) };
        if (t->Drawn(entity, set, joint, &row) != Ok) return false;
        bone = new BoneDrawnRow(new WorldPosition(row.X, row.Y, row.Z), row.Rotation, row.LocalPosition, row.LocalRotation,
            row.LocalScale);
        return true;
    }

    // Where a bone is in the character needs the player skeleton's parents: read once the game's resources can be.
    private void SendSkeleton()
    {
        if (_skeletonSent || T == null || !ReflectedResources.Available) return;
        long[]? joints;
        try
        {
            joints = ReflectedResources.Get(PlayerSkeleton, "keen::ModelHierarchyResource")?.GetAll<long>("jointParentIndices");
        }
        catch (Exception e) when (e is ArgumentException or InvalidDataException or InvalidOperationException)
        {
            Warn($"the player skeleton can't be read, so where a mod's bone is stays unknown: {e.Message}");
            return;
        }
        if (joints is not null) SendSkeleton(joints);
    }

    internal void SendSkeleton(IReadOnlyList<long> joints)
    {
        var t = T;
        if (t == null || joints.Count != PlayerJoints) return;
        var parents = new ushort[PlayerJoints];
        for (var i = 0; i < parents.Length; i++)
            parents[i] = joints[i] >= 0 && joints[i] < PlayerJoints ? (ushort)joints[i] : ushort.MaxValue;
        fixed (ushort* p = parents) _skeletonSent = t->SetPlayerSkeleton(Owner, p, (uint)parents.Length) == Ok;
    }

    private void SendSets() => Send(_sets.Select(s => (s.Set, s.Path, BoneCatalog.FindSet(s.Set)?.Full)), T == null ? null : T->SetSets);

    // clips of the player's bones only (set 0) are the other sink's
    private void SendClips() =>
        Send(_clips.Where(c => c.Set != 0).Select(c => (c.Clip, c.Path, BoneCatalog.FindClip(c.Clip)?.Full)), T == null ? null : T->SetClips);

    private void Send(IEnumerable<(uint Number, string Path, string? Name)> files,
        delegate* unmanaged[Cdecl]<ulong, FileRow*, uint, uint, int> set)
    {
        if (set == null) return;
        var read = new List<(uint Number, byte[] Bytes, byte[] Name)>();
        foreach (var (number, path, name) in files)
        {
            if (number == 0) Warn($"{path} is left out: it has no number");
            else if (ReadFile(path) is { } bytes) read.Add((number, bytes, Encoding.UTF8.GetBytes(name ?? Path.GetFileName(path))));
        }
        // native takes a list whole or not at all: when it refuses one, each file is tried alone and the good ones are sent,
        // so one mod's broken file doesn't take every mod's bones with it
        if (Hand(set, read) == Ok || read.Count <= 1) return;
        Hand(set, read.Where(f => Hand(set, [f]) == Ok).ToList());
    }

    private int Hand(delegate* unmanaged[Cdecl]<ulong, FileRow*, uint, uint, int> set, IReadOnlyList<(uint Number, byte[] Bytes, byte[] Name)> files)
    {
        var pins = new GCHandle[files.Count * 2];
        var rows = new FileRow[files.Count];
        try
        {
            for (var i = 0; i < files.Count; i++)
            {
                pins[i * 2] = GCHandle.Alloc(files[i].Bytes, GCHandleType.Pinned);
                pins[i * 2 + 1] = GCHandle.Alloc(files[i].Name, GCHandleType.Pinned);
                rows[i] = new FileRow
                {
                    Number = files[i].Number, Size = (uint)files[i].Bytes.Length, Bytes = (byte*)pins[i * 2].AddrOfPinnedObject(),
                    Name = (byte*)pins[i * 2 + 1].AddrOfPinnedObject(), NameLength = (ulong)files[i].Name.Length,
                };
            }
            fixed (FileRow* p = rows) return set(Owner, p, (uint)rows.Length, (uint)sizeof(FileRow));
        }
        finally
        {
            foreach (var pin in pins)
                if (pin.IsAllocated) pin.Free();
        }
    }

    // The files come from mods: one too big or unreadable is left out and said. Native checks what is in them.
    private static byte[]? ReadFile(string path)
    {
        try
        {
            if (new FileInfo(path).Length <= MaxFileBytes) return File.ReadAllBytes(path);
            Warn($"{path} is left out: it is bigger than {MaxFileBytes >> 20} MiB");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Warn($"{path} can't be read: {e.Message}");
        }
        return null;
    }

    // Native takes a list whole or not at all, and refuses one with a number in it that is none or beyond any body.
    private static void Refused(string what, uint entity, IEnumerable<string> names) => BoneRuntime.Once($"own:{what}:{entity}", LogLevel.Warn,
        $"visuals: bones: the {what} of character {entity} are not drawn, a number in them can't be used: {string.Join(", ", names.Distinct().Take(8))}");

    private static void Warn(string text) => Backend.Current.Log(0, LogLevel.Warn, "visuals: bones: " + text);
}

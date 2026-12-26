// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln.Host;

/// <summary>Kiln's crash guard (kiln.start_guard, native/core/abi/services/kiln_start_guard.h) for .NET mods: a start is
/// written down until it returns; a mod the game crashed in, or whose start was cut off twice, is skipped until its file
/// changes or Try again.</summary>
internal interface IStartGuard
{
    /// <summary>Null: start the mod, then <see cref="End"/> with <paramref name="ticket"/> when the start returns (however it
    /// returns). Else why it is skipped (<see cref="StartGuardReasons"/>): do not start it.</summary>
    /// <param name="id">The mod's id.</param>
    /// <param name="name">Its display name.</param>
    /// <param name="files">Its DLL and manifest, or its package: once the first is gone, so is the mod.</param>
    /// <param name="fingerprint">Used instead of the files' bytes when not empty.</param>
    /// <param name="neededBy">The mods that do not start without it: what a world would lose of theirs counts too.</param>
    /// <param name="ticket">For <see cref="End"/>; 0 when nothing was written down.</param>
    string? Begin(string id, string name, IReadOnlyList<string> files, string fingerprint, IReadOnlyList<string> neededBy, out ulong ticket);
    void End(ulong ticket);
    /// <summary>An exception nobody handled is about to end the process, on this thread: the starts running now are written
    /// down as crashed.</summary>
    void Crashing(uint code);
    /// <summary>Every loader's skipped mods on this side.</summary>
    IReadOnlyList<SkippedStart> Skipped();
    /// <summary>Try again: false when it was not listed.</summary>
    bool Clear(string kind, string id);
}

/// <summary>The guard over kiln-core's service. Without the service (an older kiln-core, a test host) every mod simply
/// starts.</summary>
internal sealed unsafe class NativeStartGuard(IHostServices host) : IStartGuard
{
    public const string Kind = "kiln";
    private const uint SkippedCutOff = 2;  // KILN_START_SKIPPED_CUT_OFF
    private const int MaxFiles = 64, MaxNeededBy = 1024;

    [StructLayout(LayoutKind.Sequential)]
    private struct StartMod
    {
        public uint Size, Flags;
        public KilnStr Kind, Id, Name;
        public KilnStr* Files;
        public uint FileCount, Reserved;
        public KilnStr Fingerprint;
        public KilnStr* NeededBy;
        public uint NeededByCount, Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SkippedMod
    {
        public uint Size;
        public fixed byte Kind[32];
        public fixed byte Id[128];
        public fixed byte Name[128];
        public fixed byte Since[32];
        public uint Why;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<StartMod*, ulong*, uint*, int> Begin;
        public delegate* unmanaged[Cdecl]<ulong, int> End;
        public delegate* unmanaged[Cdecl]<uint*, int> Count;
        public delegate* unmanaged[Cdecl]<uint, SkippedMod*, int> Get;
        public delegate* unmanaged[Cdecl]<KilnStr, KilnStr, int> Clear;
        public delegate* unmanaged[Cdecl]<uint, int> Crashing;
    }

    private Table* _table;  // kiln-core's own, there for good: kept, so that Crashing looks nothing up

    private Table* Service()
    {
        if (_table != null) return _table;
        var table = (Table*)host.Service("kiln.start_guard", 1);
        return table != null && table->Version >= 1 && table->Size >= (uint)sizeof(Table) ? _table = table : null;
    }

    public string? Begin(string id, string name, IReadOnlyList<string> files, string fingerprint, IReadOnlyList<string> neededBy, out ulong ticket)
    {
        ticket = 0;
        var table = Service();
        if (table == null) return null;
        var held = new List<nint>();
        KilnStr Str(string text)
        {
            var length = Encoding.UTF8.GetByteCount(text);
            var bytes = (byte*)NativeMemory.Alloc((nuint)length + 1);
            held.Add((nint)bytes);
            Encoding.UTF8.GetBytes(text, new Span<byte>(bytes, length));
            return new KilnStr { Ptr = bytes, Len = (nuint)length };
        }
        KilnStr* Strs(IReadOnlyList<string> texts, int count)
        {
            var list = (KilnStr*)NativeMemory.Alloc((nuint)Math.Max(1, count), (nuint)sizeof(KilnStr));
            held.Add((nint)list);
            for (var i = 0; i < count; i++) list[i] = Str(texts[i]);
            return list;
        }
        try
        {
            int fileCount = Math.Min(files.Count, MaxFiles), neededByCount = Math.Min(neededBy.Count, MaxNeededBy);
            var mod = new StartMod
            {
                Size = (uint)sizeof(StartMod), Kind = Str(Kind), Id = Str(id), Name = Str(name),
                Files = Strs(files, fileCount), FileCount = (uint)fileCount, Fingerprint = Str(fingerprint),
                NeededBy = Strs(neededBy, neededByCount), NeededByCount = (uint)neededByCount,
            };
            ulong taken = 0;
            uint skip = 0;
            if (table->Begin(&mod, &taken, &skip) != 0) return null;  // nothing written down: the mod starts all the same
            ticket = taken;
            return skip switch { 0 => null, SkippedCutOff => StartGuardReasons.CutOff, _ => StartGuardReasons.Crashed };
        }
        finally
        {
            foreach (var memory in held) NativeMemory.Free((void*)memory);
        }
    }

    public void End(ulong ticket)
    {
        var table = Service();
        if (table != null && ticket != 0) table->End(ticket);
    }

    // A start came before every crash that matters, so the table is known here; with none there is nothing to say.
    public void Crashing(uint code)
    {
        if (_table != null) _table->Crashing(code);
    }

    public IReadOnlyList<SkippedStart> Skipped()
    {
        var table = Service();
        uint count = 0;
        if (table == null || table->Count(&count) != 0) return [];
        var all = new List<SkippedStart>();
        for (uint i = 0; i < count; i++)
        {
            var entry = new SkippedMod { Size = (uint)sizeof(SkippedMod) };
            if (table->Get(i, &entry) != 0) continue;
            DateTimeOffset? since = DateTimeOffset.TryParse(Text(entry.Since, 32), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : null;
            all.Add(new SkippedStart(Text(entry.Kind, 32), Text(entry.Id, 128), Text(entry.Name, 128), since, entry.Why != SkippedCutOff));
        }
        return all;
    }

    public bool Clear(string kind, string id)
    {
        var table = Service();
        if (table == null) return false;
        var kindBytes = Encoding.UTF8.GetBytes(kind);
        var idBytes = Encoding.UTF8.GetBytes(id);
        fixed (byte* k = kindBytes)
        fixed (byte* i = idBytes)
            return table->Clear(new KilnStr { Ptr = k, Len = (nuint)kindBytes.Length },
                new KilnStr { Ptr = i, Len = (nuint)idBytes.Length }) == 0;
    }

    private static string Text(byte* text, int max)
    {
        var end = new ReadOnlySpan<byte>(text, max).IndexOf((byte)0);
        return Encoding.UTF8.GetString(text, end < 0 ? max : end);
    }
}

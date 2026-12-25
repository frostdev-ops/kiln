// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln.Host;

/// <summary>Kiln's crash guard (kiln.start_guard, native/core/abi/services/kiln_start_guard.h) for .NET mods: a start is
/// written down until it returns; a mod whose last start never returned is skipped until its file changes or
/// Try again.</summary>
internal interface IStartGuard
{
    /// <summary>False: the mod's last start never returned, do not start it. True: start it, then <see cref="End"/> with
    /// <paramref name="ticket"/> when the start returns (however it returns).</summary>
    bool Begin(string id, string name, IReadOnlyList<string> files, string fingerprint, out ulong ticket);
    void End(ulong ticket);
    /// <summary>Every loader's skipped mods on this side.</summary>
    IReadOnlyList<SkippedStart> Skipped();
    /// <summary>Try again: false when it was not listed.</summary>
    bool Clear(string kind, string id);
}

/// <summary>The words of a skipped start, and the guard over kiln-core's service. Without the service (an older kiln-core,
/// a test host) every mod simply starts.</summary>
internal sealed unsafe class NativeStartGuard(IHostServices host) : IStartGuard
{
    public const string Kind = "kiln";
    public const string Reason = "skipped, the game may have crashed while it was starting";

    [StructLayout(LayoutKind.Sequential)]
    private struct StartMod
    {
        public uint Size, Flags;
        public KilnStr Kind, Id, Name;
        public KilnStr* Files;
        public uint FileCount, Reserved;
        public KilnStr Fingerprint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SkippedMod
    {
        public uint Size;
        public fixed byte Kind[32];
        public fixed byte Id[128];
        public fixed byte Name[128];
        public fixed byte Since[32];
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
    }

    private Table* Service()
    {
        var table = (Table*)host.Service("kiln.start_guard", 1);
        return table != null && table->Version >= 1 && table->Size >= (uint)sizeof(Table) ? table : null;
    }

    public bool Begin(string id, string name, IReadOnlyList<string> files, string fingerprint, out ulong ticket)
    {
        ticket = 0;
        var table = Service();
        if (table == null) return true;
        var held = new List<nint>();
        KilnStr Str(string text)
        {
            var length = Encoding.UTF8.GetByteCount(text);
            var bytes = (byte*)NativeMemory.Alloc((nuint)length + 1);
            held.Add((nint)bytes);
            Encoding.UTF8.GetBytes(text, new Span<byte>(bytes, length));
            return new KilnStr { Ptr = bytes, Len = (nuint)length };
        }
        try
        {
            var count = Math.Min(files.Count, 64);
            var list = (KilnStr*)NativeMemory.Alloc((nuint)Math.Max(1, count), (nuint)sizeof(KilnStr));
            held.Add((nint)list);
            for (var i = 0; i < count; i++) list[i] = Str(files[i]);
            var mod = new StartMod
            {
                Size = (uint)sizeof(StartMod), Kind = Str(Kind), Id = Str(id), Name = Str(name),
                Files = list, FileCount = (uint)count, Fingerprint = Str(fingerprint),
            };
            ulong taken = 0;
            uint skip = 0;
            if (table->Begin(&mod, &taken, &skip) != 0) return true;  // nothing written down: the mod starts all the same
            ticket = taken;
            return skip == 0;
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
            all.Add(new SkippedStart(Text(entry.Kind, 32), Text(entry.Id, 128), Text(entry.Name, 128), since));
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

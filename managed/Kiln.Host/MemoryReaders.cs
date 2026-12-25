// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Kiln.Host;

/// <summary>The process's and the machine's memory as Windows (and Wine) report it, and the .NET runtime's. Where a call
/// is not there or fails, its values are null.</summary>
internal static unsafe class MemoryReaders
{
    private static readonly delegate* unmanaged<nint, ProcessCounters*, uint, int> Counters;
    private static readonly delegate* unmanaged<MemoryStatus*, int> Status;

    static MemoryReaders()
    {
        if (!OperatingSystem.IsWindows() || !NativeLibrary.TryLoad("kernel32.dll", out var kernel)) return;
        if (NativeLibrary.TryGetExport(kernel, "K32GetProcessMemoryInfo", out var counters))
            Counters = (delegate* unmanaged<nint, ProcessCounters*, uint, int>)counters;
        if (NativeLibrary.TryGetExport(kernel, "GlobalMemoryStatusEx", out var status))
            Status = (delegate* unmanaged<MemoryStatus*, int>)status;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessCounters  // PROCESS_MEMORY_COUNTERS
    {
        public uint Size, PageFaults;
        public nuint PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool, Pagefile, PeakPagefile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus  // MEMORYSTATUSEX
    {
        public uint Length, Load;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    public static MemoryReading Read(bool wine)
    {
        var committed = GC.GetGCMemoryInfo().TotalCommittedBytes;  // 0 before the first collection
        var r = new MemoryReading { Dotnet = committed > 0 ? committed : GC.GetTotalMemory(false) };
        var process = new ProcessCounters { Size = (uint)sizeof(ProcessCounters) };
        if (Counters != null && Counters(-1, &process, process.Size) != 0)  // -1: this process
            r = r with { Process = (long)process.WorkingSet, ProcessPeak = (long)process.PeakWorkingSet };
        var machine = new MemoryStatus { Length = (uint)sizeof(MemoryStatus) };
        if (Status != null && Status(&machine) != 0)
            r = r with { RamFree = (long)machine.AvailPhys, RamTotal = (long)machine.TotalPhys, CommitFree = wine ? null : (long)machine.AvailPageFile };
        return r;
    }
}

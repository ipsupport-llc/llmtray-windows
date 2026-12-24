using System.Runtime.InteropServices;
using LLMTray.Core.Models;

namespace LLMTray.App.Interop;

/// <summary>This PC's memory, and what one process takes of it and of the graphics cards.</summary>
static class ProcessMemory
{
    /// <summary>The PC's physical memory (not the .NET heap's limit).</summary>
    public static long Installed()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) ? (long)status.TotalPhys : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
    }

    /// <summary>What the process takes, as Task Manager counts it; null when it's gone. Takes some milliseconds: not on the UI thread.</summary>
    public static MemoryInUse? Of(int processId)
    {
        long ram;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            ram = process.WorkingSet64;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
        var (card, shared) = Graphics(processId);
        return new(ram, card, shared);
    }

    /// <summary>Windows' "GPU Process Memory" counters; zeros on a PC without a graphics driver that has them.</summary>
    static (long Card, long Shared) Graphics(int processId)
    {
        if (PdhOpenQueryW(null, 0, out var query) != 0) return (0, 0);
        try
        {
            if (PdhAddEnglishCounterW(query, @"\GPU Process Memory(*)\Dedicated Usage", 0, out var card) != 0
                || PdhAddEnglishCounterW(query, @"\GPU Process Memory(*)\Shared Usage", 0, out var shared) != 0
                || PdhCollectQueryData(query) != 0) return (0, 0);
            return (Sum(card, processId), Sum(shared, processId));
        }
        finally
        {
            PdhCloseQuery(query);
        }
    }

    /// <summary>The process's instances added up: one per card, named "pid_1234_luid_…".</summary>
    static long Sum(nint counter, int processId)
    {
        uint size = 0;
        if (PdhGetFormattedCounterArrayW(counter, FormatLarge, ref size, out _, 0) != MoreData || size == 0) return 0;
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArrayW(counter, FormatLarge, ref size, out var count, buffer) != 0) return 0;
            var mine = $"pid_{processId}_";
            long total = 0;
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<CounterItem>(buffer + i * Marshal.SizeOf<CounterItem>());
                // 0 and 1: valid data, new data.
                if (item.Status <= 1 && Marshal.PtrToStringUni(item.Name)?.StartsWith(mine, StringComparison.Ordinal) == true) total += item.Value;
            }
            return total;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    const uint FormatLarge = 0x400;
    const uint MoreData = 0x800007D2;

    /// <summary>PDH_FMT_COUNTERVALUE_ITEM_W; the value starts at 16 in a 64-bit process, after its status' padding.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct CounterItem
    {
        public nint Name;
        public uint Status;
        public long Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    static extern uint PdhOpenQueryW(string? source, nint userData, out nint query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    static extern uint PdhAddEnglishCounterW(nint query, string path, nint userData, out nint counter);

    [DllImport("pdh.dll")]
    static extern uint PdhCollectQueryData(nint query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, out uint count, nint items);

    [DllImport("pdh.dll")]
    static extern uint PdhCloseQuery(nint query);
}

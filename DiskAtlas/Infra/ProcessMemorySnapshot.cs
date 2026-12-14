using System.Runtime.InteropServices;

namespace DiskAtlas.Infra;

internal readonly record struct ProcessMemorySnapshot(long WorkingSetBytes, long? PrivateWorkingSetBytes)
{
    public static ProcessMemorySnapshot Read()
    {
        uint size = (uint)Marshal.SizeOf<ProcessMemoryCountersEx2>();
        var counters = new ProcessMemoryCountersEx2 { Size = size };
        if (K32GetProcessMemoryInfo(new IntPtr(-1), ref counters, size) != 0 &&
            counters.PrivateWorkingSet != 0 && counters.PrivateWorkingSet <= counters.WorkingSet)
        {
            return new((long)counters.WorkingSet, (long)counters.PrivateWorkingSet);
        }

        return new(Environment.WorkingSet, null);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx2
    {
        public uint Size;
        public uint PageFaults;
        public nuint PeakWorkingSet;
        public nuint WorkingSet;
        public nuint PeakPagedPool;
        public nuint PagedPool;
        public nuint PeakNonPagedPool;
        public nuint NonPagedPool;
        public nuint Pagefile;
        public nuint PeakPagefile;
        public nuint PrivateCommit;
        public nuint PrivateWorkingSet;
        public ulong SharedCommit;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int K32GetProcessMemoryInfo(nint process, ref ProcessMemoryCountersEx2 counters, uint size);
}

using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace DiskAtlas.Infra;

internal sealed class IndexMemoryPressureException : IOException
{
    internal IndexMemoryPressureException()
        : base(L10n.T("系统可用内存不足，已暂停当前提取任务。", "Available system RAM is low; the current extraction task was paused."))
    {
    }
}

internal static class IndexMemoryPressure
{
    private struct MemoryStatus
    {
        internal uint Size;
        internal uint Load;
        internal ulong Total;
        internal ulong Available;
        internal ulong PageTotal;
        internal ulong PageAvailable;
        internal ulong VirtualTotal;
        internal ulong VirtualAvailable;
        internal ulong ExtendedVirtual;
    }

    private const long MiB = 1048576L;
    private const long GiB = 1073741824L;
    private const long PauseBelow = 2000L * MiB;
    private const long ResumeAbove = 2200L * MiB;
    private const long CancelBelow = 1690L * MiB;

    private static long _lastCollect;

    internal static int OcrConcurrency
    {
        get
        {
            var (total, free) = Read();
            return OcrLanesAt(total, free, Environment.ProcessorCount);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    internal static (long Total, long Free) Read()
    {
        var status = new MemoryStatus { Size = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status))
            return (16L * GiB, long.MaxValue);
        return ((long)status.Total, (long)status.Available);
    }

    internal static int OcrLanesAt(long total, long free, int cores)
    {
        if (cores < 4 || total < 8L * GiB || free < 5L * GiB || free > total)
            return 1;
        return 2;
    }

    internal static bool CanRetainOcr(long privateBytes, int requests) =>
        Read().Free >= 2150L * MiB && privateBytes < 240L * MiB && requests < 128;

    internal static int WorkerCount(bool heavy)
    {
        var (total, free) = Read();
        return WorkersAt(total, free, Environment.ProcessorCount, heavy);
    }

    internal static int WorkersAt(long total, long free, int processors, bool heavy)
    {
        if (free < 3L * GiB) return 1;
        if (heavy) return 2;
        return Math.Clamp(processors - 2, 1, (total < 24L * GiB || free < 5L * GiB) ? 4 : 12);
    }

    internal static void WaitForHeadroom(
        CancellationToken token,
        Action? releaseIdle = null,
        Action<string>? status = null,
        bool retryingOcr = false,
        int extraMiB = 0,
        int reserveMiB = 0,
        Action<bool>? progressWaiting = null)
    {
        token.ThrowIfCancellationRequested();
        IndexDiskSpace.CheckPauseSignal();
        var watch = Stopwatch.StartNew();
        string waitingMessage = L10n.T(
            "系统内存紧张，已保留进度；可用内存恢复后将自动继续…",
            "Waiting for available RAM. Progress is saved and indexing will resume automatically.");
        long extra = (long)Math.Max(0, extraMiB) * MiB;
        long reserve = (long)Math.Max(0, reserveMiB) * MiB;
        bool waiting = false;
        bool paused;
        try
        {
            paused = WaitWithSensor(
                () => Read().Free,
                () =>
                {
                    int waitMs = watch.ElapsedMilliseconds < 6000 ? 250 : watch.ElapsedMilliseconds < 60000 ? 750 : 1500;
                    if (token.WaitHandle.WaitOne(waitMs))
                        token.ThrowIfCancellationRequested();
                    IndexDiskSpace.CheckPauseSignal();
                },
                () =>
                {
                    waiting = true;
                    progressWaiting?.Invoke(true);
                    status?.Invoke(waitingMessage);
                    releaseIdle?.Invoke();
                    long now = Environment.TickCount64;
                    long last = Interlocked.Read(ref _lastCollect);
                    if (now - last > 90000 && Interlocked.CompareExchange(ref _lastCollect, now, last) == last)
                    {
                        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                    }
                },
                maxSamples: null,
                pause: retryingOcr ? (ResumeAbove + extra) : (PauseBelow + reserve),
                resume: ResumeAbove + extra + reserve);
        }
        finally
        {
            if (waiting) progressWaiting?.Invoke(false);
        }
        if (paused)
            status?.Invoke(L10n.T("可用内存已恢复，正在继续索引…", "Available RAM recovered. Resuming indexing…"));
    }

    internal static bool WaitWithSensor(
        Func<long> sample, Action wait, Action onLow,
        int? maxSamples = null, long pause = PauseBelow, long resume = ResumeAbove)
    {
        if (sample() >= pause) return false;
        onLow();
        int stable = 0;
        for (int i = 0; !maxSamples.HasValue || i < maxSamples.Value; i++)
        {
            wait();
            stable = sample() >= resume ? stable + 1 : 0;
            if (stable >= 3) return true;
        }
        throw new IndexMemoryPressureException();
    }

    internal static T RunOcrWithPressureRetry<T>(Func<T> process, Action<int> prepare, bool indexing, CancellationToken token)
    {
        int attempt = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            prepare(attempt);
            try { return process(); }
            catch (IndexMemoryPressureException) when (indexing)
            {
                attempt = Math.Min(8, attempt + 1);
            }
        }
    }

    internal static int ParserReserveMiB(long estimatedBytes) =>
        (int)Math.Clamp((estimatedBytes + MiB - 1) / MiB, 0L, 384L);

    internal static long ParserBudget(long available) =>
        Math.Clamp((available - ResumeAbove) / 4, 48L * MiB, 320L * MiB);

    internal static long QueueBudget(long available) =>
        Math.Clamp((available - ResumeAbove) / 16, 8L * MiB, 48L * MiB);

    internal static bool IsOcrCritical(long workerBytes) =>
        Read().Free < CancelBelow + (workerBytes >= 448L * MiB ? 256L * MiB : 0L);
}

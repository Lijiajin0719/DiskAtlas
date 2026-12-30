using System.Runtime.InteropServices;
using System.Text;

namespace DiskAtlas.Infra;

internal static class IndexDiskSpace
{
    // Leave room for Windows and for rolling back a failed write.
    internal const long ReserveBytes = 512L * 1024 * 1024;
    internal const long SystemReserveBytes = 1024L * 1024 * 1024;
    private static long _signalChecked;

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpace(string directory, out ulong available, out ulong size, out ulong free);

    internal static long? Available(string path)
    {
        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
            while (!string.IsNullOrEmpty(directory))
            {
                if (GetDiskFreeSpace(directory, out ulong available, out _, out _))
                    return (long)Math.Min(available, (ulong)long.MaxValue);
                directory = Path.GetDirectoryName(directory);
            }
            return null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (ArgumentException) { return null; }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string path, StringBuilder volume, uint length);

    internal static long ReserveFor(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(Environment.SystemDirectory);
            var mount = new StringBuilder(1024);
            string volume = GetVolumePathName(full, mount, (uint)mount.Capacity)
                ? mount.ToString() : Path.GetPathRoot(full) ?? "";
            return string.Equals(volume, root, StringComparison.OrdinalIgnoreCase) ? SystemReserveBytes : ReserveBytes;
        }
        catch (ArgumentException) { return SystemReserveBytes; }
    }

    internal static bool CanWrite(long? available, long additional = 0, long reserve = ReserveBytes) =>
        available is null || available >= reserve && available - reserve >= Math.Max(0, additional);

    internal static bool CanWrite(string path, long additional = 0) =>
        CanWrite(Available(path), additional, ReserveFor(path));

    internal static void CheckPauseSignal()
    {
        if (string.IsNullOrEmpty(Paths.DataDir)) return;
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _signalChecked) < 400) return;
        if (File.Exists(Path.Combine(Paths.DataDir, "pause-index.flag")))
            throw new OperationCanceledException(L10n.T("本地监控暂停了索引，当前未完成。", "Index paused by local monitor; incomplete."));
        Interlocked.Exchange(ref _signalChecked, now);
    }

    internal static void Require(string path, long additional = 0)
    {
        CheckPauseSignal();
        long reserve = ReserveFor(path);
        if (CanWrite(Available(path), additional, reserve)) return;
        var drive = Path.GetPathRoot(path) ?? path;
        string minimum = reserve == SystemReserveBytes ? "1 GiB" : "512 MiB";
        throw new IOException(L10n.T(
            $"索引已暂停：{drive} 可用空间不足。保留至少 {minimum}，释放空间或在设置中选择其它数据目录后重试。",
            $"Indexing paused: {drive} is low on space. Keep at least {minimum} free, or choose another data folder in Settings and try again."));
    }
}


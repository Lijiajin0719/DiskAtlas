using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DiskAtlas.Core.Background;

internal static class BackgroundInventory
{
    internal static BackgroundSnapshot Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var notices = new List<string>();
        var processes = ReadProcesses(token, notices);
        var logins = ReadLogins(token, notices);
        var services = new List<BackgroundService>();
        try { ServiceInventory.Collect(services, token); }
        catch (Win32Exception ex) { notices.Add((L10n.IsEnglish ? $"Incomplete service list ({ex.NativeErrorCode})" : $"服务清单不完整（{ex.NativeErrorCode}）")); }
        return new BackgroundSnapshot(processes, logins, services, notices);
    }

    private static List<BackgroundProcess> ReadProcesses(CancellationToken token, List<string> notices)
    {
        var windows = new HashSet<int>();
        if (!EnumWindows((hwnd, _) =>
            {
                if (IsWindowVisible(hwnd) && GetWindow(hwnd, 4) == 0 &&
                    (DwmGetWindowAttribute(hwnd, 14, out int cloaked, 4) != 0 || cloaked == 0))
                {
                    GetWindowThreadProcessId(hwnd, out int id);
                    windows.Add(id);
                }
                return true;
            }, 0))
            notices.Add(L10n.T("窗口状态不完整", "Some windows could not be checked"));

        long captured = DateTime.UtcNow.ToFileTimeUtc();
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) throw new Win32Exception();
        var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
        if (!Process32FirstW(snapshot, ref entry)) throw new Win32Exception();
        var result = new List<BackgroundProcess>();
        var path = new StringBuilder(32768);
        var counters = new MemoryCounters { Size = Marshal.SizeOf<MemoryCounters>() };
        do
        {
            token.ThrowIfCancellationRequested();
            if (entry.Id == 0) continue;
            using var handle = OpenProcess(0x1000, false, entry.Id);
            string? exe = null;
            long started = 0, working = -1;
            if (!handle.IsInvalid)
            {
                if (GetProcessTimes(handle, out long stamp, out _, out _, out _))
                {
                    if (stamp > captured) continue;
                    started = stamp;
                }
                int size = path.Capacity;
                if (QueryFullProcessImageNameW(handle, 0, path, ref size)) exe = path.ToString();
                if (K32GetProcessMemoryInfo(handle, ref counters, counters.Size)) working = (long)counters.WorkingSet;
            }
            result.Add(new BackgroundProcess(entry.Id, entry.ParentId, started, entry.Name, exe,
                windows.Contains(entry.Id), working));
        } while (Process32NextW(snapshot, ref entry));
        if (Marshal.GetLastWin32Error() != 18) notices.Add(L10n.T("部分进程未能枚举", "Some processes could not be listed"));
        return result;
    }

    private static List<LoginItem> ReadLogins(CancellationToken token, List<string> notices)
    {
        var result = new List<LoginItem>();
        const string key = @"Software\Microsoft\Windows\CurrentVersion\Run";
        foreach (var (hive, view, source) in new[]
        {
            (RegistryHive.CurrentUser, RegistryView.Registry64, L10n.T("个人 · Run", "User · Run")),
            (RegistryHive.LocalMachine, RegistryView.Registry64, L10n.T("全局 · Run", "PC · Run")),
            (RegistryHive.LocalMachine, RegistryView.Registry32, L10n.T("全局 · Run32", "PC · Run32"))
        })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var run = root.OpenSubKey(key, false);
                if (run == null) continue;
                foreach (string name in run.GetValueNames())
                {
                    token.ThrowIfCancellationRequested();
                    if (name.Length == 0) continue;
                    var command = run.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                    result.Add(new LoginItem(name, ParseExecutable(command), source));
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            { notices.Add((L10n.IsEnglish ? $"{source} list incomplete" : $"{source} 不完整")); }
        }
        foreach (var (folder, source) in new[]
        {
            (Environment.SpecialFolder.Startup, L10n.T("个人 · 启动目录", "User · Startup")),
            (Environment.SpecialFolder.CommonStartup, L10n.T("全局 · 启动目录", "PC · Startup"))
        })
        {
            try
            {
                var root = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
                if (!LocalFolder(root)) continue;
                foreach (var file in Directory.EnumerateFiles(root))
                {
                    token.ThrowIfCancellationRequested();
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    if (ext is not (".lnk" or ".exe" or ".cmd" or ".bat" or ".vbs" or ".url" or ".ps1")) continue;
                    string? exe = ext switch { ".exe" => file, ".lnk" => Shortcut(file), _ => null };
                    result.Add(new LoginItem(Path.GetFileName(file), exe, source));
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            { notices.Add((L10n.IsEnglish ? $"{source} list incomplete" : $"{source} 不完整")); }
        }
        return result;
    }

    internal static bool LocalFolder(string path)
    {
        try
        {
            if (!DrivePath(path) || new DriveInfo(path[..3]).DriveType != DriveType.Fixed) return false;
            var chain = new Stack<string>();
            for (string? parent = path; parent != null; parent = Path.GetDirectoryName(parent)) chain.Push(parent);
            while (chain.TryPop(out string? component))
                if ((File.GetAttributes(component) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                    != FileAttributes.Directory) return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static bool DrivePath(string text) => text.Length >= 3 && char.IsAsciiLetter(text[0])
        && text[1] == ':' && text[2] == '\\' && text.IndexOf(':', 2) < 0;

    internal static string? ParseExecutable(string? command)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > 32767) return null;
        string text = command.Trim();
        if (text.StartsWith('"'))
        {
            int end = text.IndexOf('"', 1);
            if (end < 1 || end + 1 < text.Length && !char.IsWhiteSpace(text[end + 1])) return null;
            text = text[1..end];
        }
        else
        {
            var end = text.IndexOfAny([' ', '\t']);
            if (end != -1) text = text[..end];
        }
        if (text.Contains('%'))
        {
            string[] allowed = ["%ProgramFiles%", "%ProgramFiles(x86)%", "%ProgramW6432%", "%SystemRoot%",
                "%windir%", "%LocalAppData%", "%AppData%", "%UserProfile%", "%ProgramData%", "%SystemDrive%"];
            var prefix = allowed.FirstOrDefault(x => text.StartsWith(x + "\\", StringComparison.OrdinalIgnoreCase));
            if (prefix == null || text.AsSpan(prefix.Length).Contains('%')) return null;
        }
        string expanded = Environment.ExpandEnvironmentVariables(text);
        if (expanded.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            expanded = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + expanded[11..];
        if (!DrivePath(expanded) || !expanded.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            expanded.IndexOfAny(['\0', '"', '?', '*', '\r', '\n', '|', '<', '>']) >= 0) return null;
        try { return Path.GetFullPath(expanded); }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return null; }
    }

    private static string? Shortcut(string file)
    {
        object? link = null;
        try
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return null;
            link = new ShellLink();
            ((IPersistFile)link).Load(file, 0);
            var path = new StringBuilder(32768);
            return ((IShellLink)link).GetPath(path, path.Capacity, 0, 4) == 0
                ? ParseExecutable("\"" + path + "\"") : null;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException or InvalidCastException)
        { return null; }
        finally { if (link != null) Marshal.FinalReleaseComObject(link); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, nint data, uint flags);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        internal int Size, Usage, Id;
        internal nuint Heap;
        internal int Module, Threads, ParentId, Priority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Name;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCounters
    {
        internal int Size, Faults;
        internal nuint Peak, WorkingSet, PagedPeak, Paged, NonPagedPeak, NonPaged, Pagefile, PeakPagefile;
    }

    private delegate bool WindowVisitor(nint hwnd, nint value);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor, nint value);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint which);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(nint hwnd, out int id);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle handle, uint flags, StringBuilder path, ref int size);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(SafeProcessHandle handle, out long created,
        out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool K32GetProcessMemoryInfo(SafeProcessHandle handle, ref MemoryCounters data, int size);
}

using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace DiskAtlas.Infra;

/// <summary>Crash logging: text report plus minidump.</summary>
public static class CrashHandler
{
    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(
        IntPtr hProcess,
        int processId,
        IntPtr hFile,
        int dumpType,
        IntPtr exceptionParam,
        IntPtr userStreamParam,
        IntPtr callbackParam);

    private const int MiniDumpWithDataSegs = 0x00000001;
    private const int MiniDumpWithIndirectlyReferencedMemory = 0x00000010;

    public static void Install()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Write(new Exception("UnhandledException", (Exception?)args.ExceptionObject), (bool)args.IsTerminating);
        };

        System.Windows.Forms.Application.ThreadException += (_, args) =>
        {
            Write(args.Exception, false);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Write(args.Exception, false);
            args.SetObserved();
        };
    }

    public static void Write(Exception exception, bool terminating)
    {
        try
        {
            Directory.CreateDirectory(Infra.Paths.CrashDir);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string logPath = Path.Combine(Infra.Paths.CrashDir, $"crash-{stamp}.log");
            var builder = new StringBuilder();

            builder.AppendLine(L10n.T("DiskAtlas 崩溃报告（本地文件，不会上传）", "DiskAtlas crash report (stored locally, not uploaded)"));
            builder.AppendLine(L10n.T("时间: ", "Time: ") + $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            builder.AppendLine(L10n.T("终态: ", "Terminating: ") + terminating);
            builder.AppendLine(L10n.T("版本: ", "Version: ") + Assembly.GetExecutingAssembly().GetName().Version);
            builder.AppendLine(L10n.T("进程: ", "Process: ") + $"{Environment.ProcessPath} (PID {Environment.ProcessId})");
            builder.AppendLine(L10n.T("管理员: ", "Administrator: ") + IsAdministrator());
            builder.AppendLine($"CLR: {RuntimeInformation.FrameworkDescription} / {RuntimeInformation.ProcessArchitecture}");
            builder.AppendLine($"OS: {RuntimeInformation.OSDescription}");
            builder.AppendLine(L10n.T("工作集: ", "Working set: ") + $"{Environment.WorkingSet / 1024 / 1024} MB");
            builder.AppendLine(L10n.T("线程数: ", "Thread count: ") + Process.GetCurrentProcess().Threads.Count);
            builder.AppendLine();
            builder.AppendLine(exception.ToString());

            foreach (var entry in Log.Current.Memory)
            {
                builder.AppendLine(entry);
            }

            File.WriteAllText(logPath, builder.ToString());
            TryWriteDump(Path.Combine(Infra.Paths.CrashDir, $"crash-{stamp}.dmp"));
            Log.Current.Write("CRASH", exception.ToString());

            Prune(Path.Combine(Infra.Paths.CrashDir), 20);
        }
        catch
        {
        }
    }

    private static void TryWriteDump(string dumpPath)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            using var file = new FileStream(dumpPath, FileMode.Create, FileAccess.Write);
            MiniDumpWriteDump(
                process.Handle,
                process.Id,
                file.SafeFileHandle.DangerousGetHandle(),
                MiniDumpWithDataSegs | MiniDumpWithIndirectlyReferencedMemory,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero);
        }
        catch
        {
        }
    }

    private static void Prune(string directory, int keep)
    {
        try
        {
            var files = new DirectoryInfo(directory).GetFiles("crash-*")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(keep);

            foreach (var file in files)
            {
                file.Delete();
            }
        }
        catch
        {
        }
    }

    public static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Autostart via HKCU Run; portable mode uses the Startup folder instead.</summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "DiskAtlas";

    public static bool IsEnabled()
    {
        if (ExistsInRunKey())
        {
            return true;
        }

        return File.Exists(StartupShortcutPath);
    }

    public static void Set(bool enabled)
    {
        try
        {
            if (enabled)
            {
                if (Infra.Paths.Portable && !Infra.Paths.InstallDirIsWritable())
                {
                    SetStartupShortcut(true);
                    RemoveRunKey();
                }
                else
                {
                    SetRunKey(true);
                    SetStartupShortcut(false);
                }
            }
            else
            {
                RemoveRunKey();
                SetStartupShortcut(false);
            }
        }
        catch (Exception ex)
        {
            Log.Current.Warn(L10n.T("设置开机自启失败: ", "Could not set startup at sign-in: ") + ex.Message);
        }
    }

    private static string StartupShortcutPath
    {
        get
        {
            string startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            return Path.Combine(startup, "DiskAtlas.lnk");
        }
    }

    private static void SetStartupShortcut(bool enabled)
    {
        string shortcut = StartupShortcutPath;
        if (!enabled)
        {
            if (File.Exists(shortcut))
            {
                File.Delete(shortcut);
            }
            return;
        }

        string exe = Environment.ProcessPath ?? string.Empty;
        string workdir = AppContext.BaseDirectory;
        string arguments = Infra.Paths.Portable ? " --portable" : string.Empty;
        string body = $"[InternetShortcut]{Environment.NewLine}URL=file:///{exe.Replace('\\', '/')}{Environment.NewLine}";
        ShellLink.Create(shortcut, exe, workdir, arguments, body);
    }

    private static bool ExistsInRunKey()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
        var value = key?.GetValue(AppName) as string;
        return !string.IsNullOrEmpty(value);
    }

    private static void SetRunKey(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
        if (key is null)
        {
            return;
        }

        if (enabled)
        {
            string exe = Environment.ProcessPath ?? string.Empty;
            key.SetValue(AppName, "\"" + exe + "\"");
        }
        else
        {
            key.DeleteValue(AppName, false);
        }
    }

    private static void RemoveRunKey() => SetRunKey(false);
}

/// <summary>Creates .lnk shortcuts via WScript.Shell, with a plain-text fallback.</summary>
public static class ShellLink
{
    public static void Create(string shortcutPath, string target, string workingDirectory, string arguments, string fallbackBody)
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                File.WriteAllText(shortcutPath, fallbackBody);
                return;
            }

            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = target;
            shortcut.WorkingDirectory = workingDirectory;
            shortcut.Arguments = arguments;
            shortcut.Description = L10n.T("DiskAtlas 快速文件检索", "DiskAtlas quick file search");
            shortcut.Save();
        }
        catch
        {
            try
            {
                File.WriteAllText(shortcutPath, fallbackBody);
            }
            catch
            {
            }
        }
    }
}

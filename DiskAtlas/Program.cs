using System.Diagnostics;
using DiskAtlas.Core;
using DiskAtlas.Core.Rules;
using DiskAtlas.Infra;
using DiskAtlas.UI;

namespace DiskAtlas;

internal static class Program
{
    private const string MutexName = @"Local\DiskAtlas-SingleInstance";

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int StartupError(IntPtr owner, string text, string caption, uint type);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            try { Log.Current.Write("FATAL", "Startup failed: " + ex); }
            catch { }
            try
            {
                StartupError(IntPtr.Zero,
                    L10n.T("DiskAtlas 未能启动：\n", "DiskAtlas could not start:\n") + ex.GetBaseException().Message,
                    "DiskAtlas", 0x00000010);
            }
            catch { }
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        Infra.Paths.Init();
        L10n.SetLanguage(AppConfig.Load(Paths.ConfigFile).UiLanguage);
        ApplicationConfiguration.Initialize();
        CrashHandler.Install();
        Log.Init(Paths.AppLogFile);
        Log.Current.Start();
        Log.Current.Write("INFO", (L10n.IsEnglish ? $"DiskAtlas started, PID={Environment.ProcessId}, arguments: {(args.Length > 0 ? string.Join(' ', args) : "(none)")}" : $"DiskAtlas 启动，PID={Environment.ProcessId}，参数：{(args.Length > 0 ? string.Join(' ', args) : "(无)")}"));

        // Dispatch headless diagnostics before elevation so they never trigger UAC.
        if (args.Any(a => a.Equals("--diagnose", StringComparison.OrdinalIgnoreCase) ||
                         a.Equals("--orphans", StringComparison.OrdinalIgnoreCase) ||
                         a.Equals("--selftest", StringComparison.OrdinalIgnoreCase) ||
                         a.Equals("--search", StringComparison.OrdinalIgnoreCase)))
        {
            return Diagnostics.Run(args);
        }

        // Per-monitor v2 comes from app.manifest: the OS rescales the window across monitors.
        var exitCode = 0;
        var shell = StartApplication(args);
        try
        {
            var main = shell.Main;
            if (main is { IsHandleCreated: true })
                main.BeginInvoke((Action)(() =>
                {
                    Log.Current.Info("UI ready; background index startup scheduled.");
                    shell.StartAsync();
                }));
            else
                shell.StartAsync();
            Application.Run(shell);
        }
        catch (Exception ex)
        {
            Log.Current.Write("FATAL", L10n.T("运行期异常：", "Unhandled exception: ") + ex);
            CrashHandler.Write(ex, true);
            try
            {
                Ui.ShowError(null, L10n.T("DiskAtlas 发生致命错误：\n", "DiskAtlas encountered a fatal error:\n") + ex.Message);
            }
            catch
            {
                MessageBox.Show(L10n.T("DiskAtlas 发生致命错误：\n", "DiskAtlas encountered a fatal error:\n") + ex.Message, "DiskAtlas", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            exitCode = 1;
        }
        finally
        {
            try
            {
                if (shell is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
            catch
            {
            }
        }

        return exitCode;
    }

    private static AppShell StartApplication(string[] args)
    {
        var explicitElevate = args.Any(a => a.Equals("--elevate", StringComparison.OrdinalIgnoreCase));
        var skipElevate = args.Any(a => a.Equals("--elevated", StringComparison.OrdinalIgnoreCase));
        var isAdmin = CrashHandler.IsAdministrator();

        if (!isAdmin && !skipElevate)
        {
            bool relaunched = Native.Win32.TryElevateSelf([.. args, "--elevated"]);
            if (relaunched)
            {
                Log.Current.Write("INFO", L10n.T("已请求提升权限（UAC），本进程退出，等待管理员实例启动", "Administrator access requested; this process is waiting for the elevated instance."));
                Environment.Exit(0);
            }

            Log.Current.Write("WARN", L10n.T("用户拒绝（或系统不允许）提升权限，进入受限模式：仅索引用户目录", "Administrator access unavailable; running in restricted mode."));
        }

        string suffix = InstanceChannel.ConfigurePortableProfile(Paths.Portable ? Paths.DataDir : null);
        var instance = AcquireInstance(MutexName + suffix, args);
        if (instance is null)
        {
            // Allow the first instance a short time to register its tray and command pipe.
            var forwarded = BuildForwardedCommand(args);
            if (forwarded is not null)
                for (int attempt = 0; attempt < 5; attempt++)
                    if (InstanceChannel.TrySend(forwarded))
                    {
                        Log.Current.Write("INFO", (L10n.IsEnglish ? $"Forwarded command to the running instance: {forwarded}" : $"已将命令转交给驻留实例：{forwarded}"));
                        Log.Current.Flush();
                        Environment.Exit(0);
                    }

            Log.Current.Write("WARN", L10n.T("实例转交通道不可用，退回'已在运行'提示", "The running instance could not receive commands."));
            Theme.SetCurrent(AppConfig.Load(Paths.ConfigFile).Theme);
            Ui.ShowInfo(null, L10n.T("DiskAtlas 已经在运行（托盘图标）。\n如需聚焦主窗口，请双击托盘图标。", "DiskAtlas is already running in the notification area.\nDouble-click its tray icon to open the main window."));
            Environment.Exit(0);
        }

        ApplyPendingDataDirSwitch();

        var config = AppConfig.Load(Paths.ConfigFile);
        L10n.SetLanguage(config.UiLanguage);
        var service = new IndexService(config, Log.Current, deferContentOpening: true);
        var shell = new AppShell(config, service, Log.Current);

        if (explicitElevate)
        {
            Log.Current.Write("INFO", L10n.T("管理员模式已启用：", "Administrator mode: ") + service.IsAdministrator);
        }

        // Portable mode must not repoint the installed app's autostart entry; the Settings switch still works.
        if (!Paths.Portable)
        {
            bool autoStart = config.AutoStart;
            _ = Task.Run(() => AutoStart.Set(autoStart));
        }
        return shell;
    }

    /// <summary>On relaunch, waits for the old process to release the mutex instead of forwarding a command.</summary>
    private static SingleInstance? AcquireInstance(string mutexName, string[] args)
    {
        var instance = SingleInstance.TryAcquire(mutexName);
        if (instance is not null || !args.Any(a => a.Equals(AppRestart.RelaunchArgument, StringComparison.OrdinalIgnoreCase)))
        {
            return instance;
        }

        for (int attempt = 0; attempt < 120 && instance is null; attempt++)
        {
            Thread.Sleep(250);
            instance = SingleInstance.TryAcquire(mutexName);
        }

        return instance;
    }

    /// <summary>Applies the pending data-directory switch before any store captures Paths.DataDir,
    /// so nothing is written to the old directory afterwards.</summary>
    private static void ApplyPendingDataDirSwitch()
    {
        IDataDirStore store = Paths.Store;
        PendingDataDirSwitch? pending = PendingDataDirSwitch.Read(store);
        if (pending is null)
        {
            return;
        }

        string source = Paths.DataDir;
        Log.Current.Write("INFO", (L10n.IsEnglish ? $"Applying data folder change: {source} → {pending.Target} ({pending.Mode})" : $"应用数据目录更改：{source} → {pending.Target}（{pending.Mode}）"));

        // The log file lives in the old directory; close it so the directory can be deleted.
        Log.Current.Dispose();

        DataDirSwitchApplier.Result? result = null;
        try
        {
            using var form = new UI.DataDirSwitchProgressForm(
                L10n.T("正在迁移数据", "Moving data"),
                L10n.IsEnglish ? $"Moving data from {source} to {pending.Target}. Leave this window open until it finishes." : $"正在把数据从 {source} 迁移到 {pending.Target}，完成前请不要关闭。");

            form.Shown += async (_, _) =>
            {
                try
                {
                    var progress = new Progress<double>(form.SetProgress);
                    result = await Task.Run(() =>
                        DataDirSwitchApplier.Apply(pending, store, progress, CancellationToken.None));
                }
                catch (Exception ex)
                {
                    result = new DataDirSwitchApplier.Result { Failed = true, Message = ex.Message };
                }

                form.Close();
            };

            form.ShowDialog();
        }
        catch (Exception ex)
        {
            result = new DataDirSwitchApplier.Result { Failed = true, Message = ex.Message };
        }

        Paths.Init(store);
        Log.Init(Paths.AppLogFile);
        Log.Current.Start();

        if (result is { Applied: true })
        {
            Log.Current.Write("INFO", (L10n.IsEnglish ? $"Data folder changed to {Paths.DataDir}" : $"数据目录已切换到 {Paths.DataDir}"));
            if (!string.IsNullOrEmpty(result.Message))
            {
                Log.Current.Write("WARN", result.Message);
            }
        }
        else if (result is { Failed: true })
        {
            Log.Current.Write("ERROR", (L10n.IsEnglish ? $"Could not change the data folder: {result.Message}" : $"数据目录更改未完成：{result.Message}"));
        }
    }

    /// <summary>Maps second-instance arguments to a forwarded command; uses --ask because --search is diagnostics.</summary>
    private static InstanceCommand? BuildForwardedCommand(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            if (arg.Equals("--ask", StringComparison.OrdinalIgnoreCase))
            {
                string query = i + 1 < args.Length ? args[i + 1] : string.Empty;
                return InstanceCommand.Search(query);
            }

            if (arg.StartsWith("--ask=", StringComparison.OrdinalIgnoreCase))
            {
                return InstanceCommand.Search(arg["--ask=".Length..]);
            }

            if (arg.Equals("--floating", StringComparison.OrdinalIgnoreCase))
            {
                return InstanceCommand.Floating();
            }
        }

        // No forwardable argument (including the internal --elevated): just focus.
        return InstanceCommand.Focus();
    }
}

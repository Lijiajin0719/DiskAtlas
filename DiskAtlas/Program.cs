using System.Diagnostics;
using DiskAtlas.Core;
using DiskAtlas.Core.Rules;
using DiskAtlas.Infra;
using DiskAtlas.UI;

namespace DiskAtlas;

internal static class Program
{
    private const string MutexName = @"Local\DiskAtlas-SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Infra.Paths.Init();
        CrashHandler.Install();
        Log.Init(Paths.AppLogFile);
        Log.Current.Start();
        Log.Current.Write("INFO", $"DiskAtlas 启动，PID={Environment.ProcessId}，参数：{(args.Length > 0 ? string.Join(' ', args) : "(无)")}");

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
            Application.Run(shell);
        }
        catch (Exception ex)
        {
            Log.Current.Write("FATAL", "运行期异常：" + ex);
            CrashHandler.Write(ex, true);
            try
            {
                Ui.ShowError(null, "DiskAtlas 发生致命错误：\n" + ex.Message);
            }
            catch
            {
                MessageBox.Show("DiskAtlas 发生致命错误：\n" + ex.Message, "DiskAtlas", MessageBoxButtons.OK, MessageBoxIcon.Error);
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
            bool relaunched = Native.Win32.TryElevateSelf(string.Join(' ', args) + " --elevated");
            if (relaunched)
            {
                Log.Current.Write("INFO", "已请求提升权限（UAC），本进程退出，等待管理员实例启动");
                Environment.Exit(0);
            }

            Log.Current.Write("WARN", "用户拒绝（或系统不允许）提升权限，进入受限模式：仅索引用户目录");
        }

        var instance = AcquireInstance(args);
        if (instance is null)
        {
            // Second instance: forward the command to the running one and exit silently.
            var forwarded = BuildForwardedCommand(args);
            if (forwarded is not null && InstanceChannel.TrySend(forwarded))
            {
                Log.Current.Write("INFO", $"已把命令转交给常驻实例：{forwarded}");
                Environment.Exit(0);
            }

            Log.Current.Write("WARN", "实例转交通道不可用，退回'已在运行'提示");
            Theme.SetCurrent(AppConfig.Load(Paths.ConfigFile).Theme);
            Ui.ShowInfo(null, "DiskAtlas 已经在运行（托盘图标）。\n如需聚焦主窗口，请双击托盘图标。");
            Environment.Exit(0);
        }

        ApplyPendingDataDirSwitch();

        var config = AppConfig.Load(Paths.ConfigFile);
        var service = new IndexService(config, Log.Current);
        var shell = new AppShell(config, service, Log.Current);
        shell.StartAsync();

        if (explicitElevate)
        {
            Log.Current.Write("INFO", "管理员模式已启用：" + service.IsAdministrator);
        }

        // Portable mode must not repoint the installed app's autostart entry; the Settings switch still works.
        if (!Paths.Portable)
        {
            AutoStart.Set(config.AutoStart);
        }
        return shell;
    }

    /// <summary>On relaunch, waits for the old process to release the mutex instead of forwarding a command.</summary>
    private static SingleInstance? AcquireInstance(string[] args)
    {
        var instance = SingleInstance.TryAcquire(MutexName);
        if (instance is not null || !args.Any(a => a.Equals(AppRestart.RelaunchArgument, StringComparison.OrdinalIgnoreCase)))
        {
            return instance;
        }

        for (int attempt = 0; attempt < 120 && instance is null; attempt++)
        {
            Thread.Sleep(250);
            instance = SingleInstance.TryAcquire(MutexName);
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
        Log.Current.Write("INFO", $"应用数据目录更改：{source} → {pending.Target}（{pending.Mode}）");

        // The log file lives in the old directory; close it so the directory can be deleted.
        Log.Current.Dispose();

        DataDirSwitchApplier.Result? result = null;
        try
        {
            using var form = new UI.DataDirSwitchProgressForm(
                "正在迁移数据",
                $"正在把数据从 {source} 迁移到 {pending.Target}，完成前请不要关闭。");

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
            Log.Current.Write("INFO", $"数据目录已切换到 {Paths.DataDir}");
            if (!string.IsNullOrEmpty(result.Message))
            {
                Log.Current.Write("WARN", result.Message);
            }
        }
        else if (result is { Failed: true })
        {
            Log.Current.Write("ERROR", $"数据目录更改未完成：{result.Message}");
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

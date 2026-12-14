using DiskAtlas.Core;
using DiskAtlas.Core.Rules;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

public sealed class AppShell : ApplicationContext
{
    internal SearchActivity Searches { get; } = new();
    private readonly Log _log;
    private ProgressWindow? _progress;
    private readonly WheelScrollBridge _wheelBridge = new();
    private CancellationTokenSource? _rebuildCts;
    private CancellationTokenSource? _initialCts;
    private bool _floatingCreationTried;
    private bool _welcomePending;
    private int _initialIndexNotification;

    /// <summary>Gate for the directory-watch toast throttle: one toast per subscription per 60 s.</summary>
    private readonly object _watchToastGate = new();
    private readonly Dictionary<string, WatchToastState> _watchToast = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Set after the user picks "run in background"; suppresses auto re-showing the progress window until the session ends.</summary>
    private bool _progressBackgrounded;

    /// <summary>Headless test/probe host: no real hotkey, no single-instance server.</summary>
    private static bool IsHeadless =>
        Environment.GetEnvironmentVariable("QUICKFIND_UI_HEADLESS") == "1";

    private bool _hotkeyRegistered;
    private string _registeredHotkey = string.Empty;

    private sealed class WatchToastState
    {
        public long LastToastTicks;
        public int Pending;
    }

    public AppShell(AppConfig config, IndexService service, Log log)
    {
        Config = config;
        Service = service;
        _log = log;
        Theme = Theme.SetCurrent(config.Theme);

        Tray = new TrayIcon(this);
        Tray.ShowMainRequested += () => ShowMain();
        Tray.ToggleFloatingRequested += () => ToggleFloating();
        Tray.TogglePauseRequested += () => TogglePause();
        Tray.RebuildRequested += () => Rebuild();
        Tray.SettingsRequested += () => { ShowMain(); Main?.ShowPage("settings"); };
        Tray.ExitRequested += () => RaiseExit();

        Main = new MainForm(this);
        Main.FormClosed += (_, _) => ExitThread();
        Main.MainWindowShown += OnMainWindowShown;

        // Registers the global hotkey once the window handle exists; failure only toasts (the key may be taken).
        // Headless mode skips registration so tests never hold a real hotkey or stall shutdown.
        Main.HandleCreated += (_, _) =>
        {
            if (!IsHeadless)
            {
                RegisterConfiguredHotkey(notifyOnFailure: true);
            }
        };

        // Single-instance commands arrive on a pipe thread; marshal to the UI thread, never touch controls there.
        // Headless mode skips the server thread, which would keep testhost alive after tests finish.
        if (!IsHeadless)
        {
            try
            {
                InstanceChannel.Start(command => PostToUi(() => HandleInstanceCommand(command)));
            }
            catch (Exception ex)
            {
                _log.Warn(L10n.T("单实例命令通道启动失败（不影响正常使用）：", "Could not start the single-instance command channel. DiskAtlas is still available: ") + ex.Message);
            }
        }

        // Routes wheel input from child controls to the scroll container.
        Application.AddMessageFilter(_wheelBridge);

        ApplyIgnoreList();
        ApplyVisibilitySettings();

        // Watch hits can arrive on any thread; coalesce here and post toasts and badges through PostToUi.
        try
        {
            DiskAtlas.Core.Insights.WatchService.Current.Hit += OnWatchHit;
        }
        catch
        {
            // Subscription failure is non-fatal; cumulative hits still show in the Insights page.
        }

        Tray.Refresh(Service.Paused, false, Service.IsBusy, Service.RestrictedMode, Service.Engine.TotalNodes);

        try
        {
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }
        catch
        {
        }

        // Subscribe Shown before Show(): MainForm.OnShown calls the same idempotent handler.
        Main.Shown += (_, _) => OnMainWindowShown();
        if (Environment.GetEnvironmentVariable("QUICKFIND_UI_HEADLESS") != "1")
        {
            ShowMain();
        }
    }

    /// <summary>Creates/shows the floating ball (idempotent). Must run on the UI thread after the main window is shown, or it stays hidden.</summary>
    private void OnMainWindowShown()
    {
        if (_floatingCreationTried)
        {
            return;
        }

        _floatingCreationTried = true;
        if (Config.FloatingWindowEnabled)
        {
            _log.Info(L10n.T("主窗口已显示，创建悬浮球", "Main window shown. Creating the Quick search button."));
            ShowFloating();
        }

        if (Config.IsFirstLaunch && !Config.OnboardingSeen && !IsHeadless &&
            Main is { IsDisposed: false, IsHandleCreated: true } main)
        {
            _welcomePending = true;
            main.BeginInvoke(() => ShowOnboarding(main));
        }
    }

    private void ShowOnboarding(Form owner)
    {
        try
        {
            if (owner.IsDisposed || owner.Disposing || !owner.Visible || Config.OnboardingSeen)
                return;

            _progress?.Hide();
            using var window = new OnboardingWindow(Theme, owner.Bounds, owner.DeviceDpi);
            window.Shown += (_, _) =>
            {
                // Persist on display, even if shutdown arrives before the click.
                Config.OnboardingSeen = true;
                SaveConfig();
            };
            if (window.ShowDialog(owner) == DialogResult.OK && !owner.IsDisposed && !owner.Disposing)
            {
                Main?.FocusSearchFromUser();
            }
        }
        catch (Exception ex)
        {
            _log.Warn(L10n.T("首次使用引导显示失败：", "Could not show the welcome screen: ") + ex.Message);
        }
        finally
        {
            _welcomePending = false;
            if (!owner.IsDisposed && !owner.Disposing && owner.Visible)
                UpdateProgressWindow(Service.Phase, Service.Status);
        }
    }

    private void OnUserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        // SystemEvents is not a UI thread. Recheck the current choice on the UI thread:
        // switching to an explicit appearance must win over a queued system notification.
        if(Main is not { IsDisposed:false, IsHandleCreated:true } main)return;
        try { main.BeginInvoke((Action)RefreshSystemAppearance); }
        catch (InvalidOperationException) { /* handle torn down during shutdown */ }
    }

    internal void RefreshSystemAppearance()
    {
        if (!string.Equals(Config.Theme,"System",StringComparison.OrdinalIgnoreCase)) return;
        if (Theme.IsDark == DiskAtlas.UI.Theme.SystemIsLight()) ApplyTheme();
    }

    public AppConfig Config { get; private set; }

    public IndexService Service { get; }

    public Theme Theme { get; private set; }

    /// <summary>Raw text of the last query, used to link opened files back to that search.</summary>
    public string LastQueryText { get; set; } = string.Empty;

    public TrayIcon Tray { get; }

    public MainForm? Main { get; private set; }

    public FloatingWindow? Floating { get; private set; }

    public event Action<IndexPhase, string>? PhaseChangedForTray;

    /// <summary>Volume discovery, index load and MFT build run on the thread pool; a million-entry load on the UI thread froze startup for seconds.</summary>
    public void StartAsync()
    {
        Service.PhaseChanged += (phase, status) =>
        {
            PostToUi(() =>
            {
                Main?.UpdateStatus(status, phase);
                UpdateProgressWindow(phase, status);
                Tray.Refresh(Service.Paused, Floating?.Visible == true, Service.IsBusy,
                    Service.RestrictedMode, Service.Engine.TotalNodes);
            });
            PhaseChangedForTray?.Invoke(phase, status);
        };

        Service.Changed += () =>
        {
            bool initial = Service.IndexLoaded && Interlocked.Exchange(ref _initialIndexNotification, 1) == 0;
            PostToUi(() => Floating?.NotifyIndexChanged(countNewFiles: !initial));
        };

        _initialCts = new CancellationTokenSource();
        _progressBackgrounded = false;
        _ = Task.Run(async () =>
        {
            try
            {
                await Service.InitializeAsync(null, _initialCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Error(L10n.T("索引初始化异常：", "Could not initialize the index: ") + ex);
            }
            finally
            {
                PostToUi(() =>
                {
                    ReleaseProgress();
                    _progressBackgrounded = false;
                    Main?.UpdateStatus(Service.Status, Service.Phase);
                    Main?.OnIndexingCompleted();
                    Tray.Refresh(Service.Paused, Floating?.Visible == true, Service.IsBusy,
                        Service.RestrictedMode, Service.Engine.TotalNodes);
                });

                _ = WarmUpSearchAsync();
            }
        });
    }

    /// <summary>JIT the common paths without taking the live search gate or scanning any drives.</summary>
    public Task WarmUpSearchAsync()
    {
        return Task.Run(() =>
        {
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                var index = new IndexEngine();
                var sample = new VolumeIndex();
                sample.Directories.Add(sample.Root);
                sample.Nodes.Add(new FileNode { Frn = 1, ParentFrn = 5 });
                sample.Names.Add("sample.log");
                index.ReplaceVolume(sample.Letter, sample);
                var search = new DiskAtlas.Core.Search.SearchEngine(index) { ChineseAssistEnabled = false };
                search.Run(DiskAtlas.Core.Search.Query.Empty, 1);
                search.Run(DiskAtlas.Core.Search.QueryParser.Parse("log"), 1);
            }
            catch
            {
            }
            finally
            {
                try { Thread.CurrentThread.Priority = ThreadPriority.Normal; } catch { }
            }
        });
    }

    /// <summary>True when progress events may pop the window. Degraded scanning counts only before the
    /// index loads; after "run in background" it stays false for the rest of the session.</summary>
    internal static bool ShouldAutoShowProgress(IndexPhase phase, bool indexLoaded, bool backgrounded)
    {
        if (backgrounded)
        {
            return false;
        }

        return phase switch
        {
            IndexPhase.Building or IndexPhase.Rebuilding => true,
            IndexPhase.DegradedScanning => !indexLoaded,
            _ => false,
        };
    }

    private ProgressWindow GetProgressWindow()
    {
        if (_progress is { IsDisposed: false }) return _progress;

        var window = new ProgressWindow(L10n.T("DiskAtlas 正在建立索引", "DiskAtlas is building the index"));
        window.CancelRequested += CancelRunningBuild;
        window.BackgroundRequested += () =>
        {
            _progressBackgrounded = true;
            _log.Info(L10n.T("用户将索引进度窗口转到后台：本次索引会话不再自动弹出", "Indexing moved to the background. The progress window will stay hidden until this session ends."));
            Tray.ShowBalloon("DiskAtlas", L10n.T("索引已在后台继续，随时可看托盘图标了解进度", "Indexing continues in the background. Hover over the tray icon to check progress."));
        };
        return _progress = window;
    }

    private void ReleaseProgress()
    {
        var window = _progress;
        _progress = null;
        window?.Dispose();
    }

    private void UpdateProgressWindow(IndexPhase phase, string status)
    {
        if (Main is not { IsDisposed: false, Disposing: false, IsHandleCreated: true }) return;
        if (_welcomePending || !ShouldAutoShowProgress(phase, Service.IndexLoaded, _progressBackgrounded))
        {
            ReleaseProgress();
            return;
        }

        var window = GetProgressWindow();
        window.Update(status, Service.ProgressIndeterminate ? double.NaN : Service.Progress * 100.0,
            L10n.IsEnglish
                ? $"{Service.Engine.TotalNodes:N0} indexed · Cancel or run in the background"
                : $"已索引 {Service.Engine.TotalNodes:N0} 项 · 可取消或转到后台");
        if (!window.Visible) window.Show();
    }

    /// <summary>Cancels the initial build or rebuild (settings page button).</summary>
    public void CancelRunningBuild()
    {
        try
        {
            _log.Info(L10n.T("用户取消索引构建", "Index build canceled by the user."));
            _initialCts?.Cancel();
            _rebuildCts?.Cancel();
        }
        catch
        {
        }
    }

    /// <summary>Posts to the UI thread; runs synchronously before the window exists.</summary>
    private void PostToUi(Action action)
    {
        var form = Main;
        if (form is null || form.IsDisposed || !form.IsHandleCreated)
        {
            try { action(); } catch { }
            return;
        }

        try
        {
            if (form.InvokeRequired)
            {
                form.BeginInvoke(action);
            }
            else
            {
                action();
            }
        }
        catch
        {
        }
    }

    public void ApplyIgnoreList()
    {
        Service.Search.IgnorePaths.Clear();
        foreach (var path in Config.IgnorePaths)
        {
            string normalized = Core.PathUtil.Normalize(path);
            if (!normalized.EndsWith("\\", StringComparison.Ordinal))
            {
                normalized += "\\";
            }
            Service.Search.IgnorePaths.Add(normalized);
        }
    }

    /// <summary>Pushes the hidden/system-file toggles to the engine.</summary>
    public void ApplyVisibilitySettings()
    {
        Service.Search.ShowHiddenFiles = Config.ShowHiddenFiles;
        Service.Search.ShowSystemFiles = Config.ShowSystemFiles;
    }

    /// <summary>Re-runs the visible page after the visibility toggles change.</summary>
    public void ApplyVisibilityChanged()
    {
        ApplyVisibilitySettings();
        Main?.RefreshVisiblePages();
    }

    /// <summary>Applies topmost and opacity to an already visible floating ball.</summary>
    public void ApplyFloatingWindowSettings()
    {
        if (Floating is null || Floating.IsDisposed)
        {
            return;
        }

        Floating.TopMost = Config.FloatingWindowTopMost;
        Floating.OpacityPercent = Config.FloatingWindowOpacity;
    }

    public void SaveConfig()
    {
        try
        {
            Config.Save(Paths.ConfigFile);
        }
        catch (Exception ex)
        {
            _log.Warn(L10n.T("保存配置失败：", "Could not save settings: ") + ex.Message);
        }
    }

    /// <summary>Re-runs the visible page after query limits change.</summary>
    public void ApplyMaxResultsChanged()
    {
        Main?.RefreshVisiblePages();
    }

    public void ApplyTheme()
    {
        if (Main is { IsDisposed:true }) return;
        if (Main is { IsHandleCreated:true, InvokeRequired:true } main)
        {
            try { main.BeginInvoke((Action)ApplyTheme); } catch(InvalidOperationException) { }
            return;
        }
        Theme = Theme.SetCurrent(Config.Theme);
        Floating?.ApplyTheme();
        _progress?.ApplyAppearance();
        if (Main is not null) { Main.ApplyTheme(); Main.UpdateStatus(Service.Status,Service.Phase); }
    }

    internal void SetAppearanceMode(string mode)
    {
        if (mode is not ("Light" or "Dark" or "System")) return;
        if (Config.Theme==mode) { if(mode=="System") RefreshSystemAppearance(); return; }
        Config.Theme=mode;
        ApplyTheme();
        SaveConfig();
    }

    public void ToggleTheme() => SetAppearanceMode(Theme.IsDark ? "Light" : "Dark");

    public void ShowMain()
    {
        if (Main is null)
        {
            return;
        }

        Main.Show();
        if (Main.WindowState == FormWindowState.Minimized)
        {
            Main.WindowState = FormWindowState.Normal;
        }

        Main.Activate();
    }

    public void ShowFloating()
    {
        ShowFloatingCore(true);
    }

    public event Action<bool>? FloatingEnabledChanged;

    // Existing visual probe suites can still instantiate real floating windows in headless
    // mode. Only the dedicated switch/round-trip fixture opts into this no-window seam.
    private static bool SimulateFloat => IsHeadless &&
        Environment.GetEnvironmentVariable("QUICKFIND_UI_SIMULATE_FLOAT") == "1";

    private FloatingWindow GetFloatingWindow()
    {
        if (Floating is null || Floating.IsDisposed)
        {
            var window = new FloatingWindow(this);
            Floating = window;
            window.FormClosed += (_, _) => { if (ReferenceEquals(Floating,window)) Floating = null; };
        }
        Floating.TopMost = Config.FloatingWindowTopMost;
        Floating.OpacityPercent = Config.FloatingWindowOpacity;
        return Floating;
    }

    internal void OpenPanelFromSidebar()
    {
        if (SimulateFloat) return;
        try
        {
            var window = GetFloatingWindow();
            if (Config.FloatingWindowEnabled) window.ShowPanelAtCursor();
            else window.ShowPanelWithoutBall(); // never silently enable a desktop overlay
        }
        catch (Exception ex) { _log.Warn(L10n.T("打开快捷检索面板失败：", "Could not open Quick search: ") + ex.Message); }
    }

    public void SetFloatingEnabled(bool enabled) => ShowFloatingCore(enabled);

    private void ShowFloatingCore(bool visible)
    {
        void Core()
        {
            bool actual;
            try
            {
                if (!SimulateFloat)
                {
                    if (visible) GetFloatingWindow().Show();
                    else if (Floating is { IsDisposed: false } window) window.Hide();
                }
                actual = SimulateFloat ? visible : Floating?.Visible == true;
            }
            catch (Exception ex)
            {
                actual = Floating?.Visible == true;
                _log.Error(L10n.T("悬浮窗操作失败：", "Quick search action failed: ") + ex);
            }
            bool changed = Config.FloatingWindowEnabled != actual;
            Config.FloatingWindowEnabled = actual;
            Tray.Refresh(Service.Paused, actual, Service.IsBusy, Service.RestrictedMode, Service.Engine.TotalNodes);
            FloatingEnabledChanged?.Invoke(actual);
            if (changed) SaveConfig();
        }
        if (Main is { IsHandleCreated: true, IsDisposed: false } main && main.InvokeRequired)
            main.BeginInvoke(Core);
        else Core();
    }

    /// <summary>Recomputes the floating ball hit area after the badge setting changes.</summary>
    public void ApplyFloatingBadgeSetting() => Floating?.RefreshBadge();

    public void ToggleFloating()
    {
        SetFloatingEnabled(!Config.FloatingWindowEnabled);
    }

    public void TogglePause()
    {
        Service.Paused = !Service.Paused;
        Tray.Refresh(Service.Paused, Floating?.Visible == true, Service.IsBusy, Service.RestrictedMode, Service.Engine.TotalNodes);
        Tray.ShowBalloon("DiskAtlas", Service.Paused ? L10n.T("索引已暂停", "Indexing paused") : L10n.T("索引已恢复", "Indexing resumed"));
    }

    public void Rebuild()
    {
        _rebuildCts?.Cancel();
        _rebuildCts = new CancellationTokenSource();
        // Each rebuild is a new session, so auto-showing the progress window is allowed again.
        _progressBackgrounded = false;
        if (!_welcomePending)
        {
            var window = GetProgressWindow();
            window.Update(L10n.T("正在重建索引…", "Rebuilding the index…"), double.NaN, L10n.T("准备中", "Getting ready"));
            if (!window.Visible) window.Show();
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Service.RebuildAsync(_rebuildCts.Token);
                Main?.BeginInvoke(() =>
                {
                    ReleaseProgress();
                    _progressBackgrounded = false;
                    Tray.ShowBalloon("DiskAtlas", L10n.T("索引重建完成：", "Index rebuilt: ") + Service.Status);
                });
            }
            catch (Exception ex)
            {
                Main?.BeginInvoke(() =>
                {
                    ReleaseProgress();
                    _progressBackgrounded = false;
                    Ui.ShowError(Main, L10n.T("重建失败：", "Index rebuild failed: ") + ex.Message);
                });
            }
        });
    }

    public void OpenDataDirectory()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", Paths.DataDir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Ui.ShowError(Main, L10n.T("打开目录失败：", "Could not open the folder: ") + ex.Message);
        }
    }

    public void ShowAbout()
    {
        Ui.ShowInfo(Main,
            $"DiskAtlas {typeof(AppShell).Assembly.GetName().Version?.ToString(3)}\n\n" +
            L10n.T("· NTFS MFT / USN Journal 全盘索引，毫秒级检索\n", "· Fast searches with NTFS MFT and USN Journal indexing\n") +
            L10n.T("· 近期新增、分类统计、清理建议、重复文件识别\n", "· Recent files, storage breakdowns, cleanup suggestions, and duplicate checks\n") +
            L10n.T("· 悬浮窗 + 托盘常驻 + 开机自启\n", "· Quick search, a system tray icon, and optional startup at sign-in\n") +
            L10n.T("· 本地运行，不联网，不上传任何数据\n\n", "· Local indexing and search. No files are uploaded.\n\n") +
            L10n.T("数据目录：", "Data folder: ") + Paths.DataDir + "\n" +
            L10n.T("运行模式：", "Mode: ") + (Service.RestrictedMode ? L10n.T("受限模式（非管理员）", "Restricted (standard user)") : L10n.T("完整模式（管理员）", "Full (administrator)")));
    }

    public void ShowSearch(string title, string query)
    {
        ShowMain();
        Main?.ShowPage("search");
        Main?.ShowSearch(title, query);
    }

    public void ReplaceConfig(AppConfig config)
    {
        Config.ApplyFrom(config);
        ApplyIgnoreList();
        ApplyVisibilitySettings();
        ApplyTheme();
        SaveConfig();

        // An imported config may carry a new hotkey; re-register at once (failure only toasts).
        RegisterConfiguredHotkey(notifyOnFailure: true);
    }

    public string? Prompt(string title, string initial, int maxLength)
    {
        if (Main is not { IsDisposed: false, Disposing: false } owner) return null;
        string? ShowPrompt()
        {
            using var form = new PromptForm(title, initial, maxLength);
            return form.ShowDialog(owner) == DialogResult.OK ? form.Value : null;
        }
        return owner.InvokeRequired ? owner.Invoke(ShowPrompt) : ShowPrompt();
    }

    /// <summary>Delete confirmation with count, total size and risk level; protected system paths are flagged loudly.</summary>
    public bool ConfirmRecycle(IReadOnlyList<(string Path, long Size)> items)
    {
        int count = items.Count;
        long totalSize = items.Where(i => i.Size > 0).Sum(i => i.Size);
        int protectedCount = 0;
        foreach (var item in items)
        {
            if (Service.Rules.IsProtected(item.Path))
            {
                protectedCount++;
            }
        }

        string riskLevel = protectedCount > 0
            ? L10n.T("高风险（包含系统保护目录）", "High (includes protected system folders)")
            : totalSize > 500L * 1024 * 1024
                ? L10n.T("中等风险（占用空间较大）", "Medium (large amount of data)")
                : L10n.T("低风险（进入回收站，可恢复）", "Low (recoverable from the Recycle Bin)");

        string message = (L10n.IsEnglish
            ? $"Move {count:N0} {(count == 1 ? "item" : "items")} ({Ui.FormatSize(totalSize)}) to the Windows Recycle Bin?\n\nRisk: {riskLevel}\n"
            : $"即将把 {count} 个对象移入 Windows 回收站，合计 {Ui.FormatSize(totalSize)}。\n\n风险等级：{riskLevel}\n") +
            L10n.T("删除操作可从回收站还原，DiskAtlas 不会执行永久删除。\n", "You can restore these items from the Recycle Bin. This action does not permanently delete them.\n");

        if (protectedCount > 0)
        {
            message += (L10n.IsEnglish
                ? $"\nWarning: {protectedCount:N0} in system folders such as Windows, Program Files, ProgramData, or the Recycle Bin. "
                : $"\n注意：其中 {protectedCount} 项位于系统目录（Windows / Program Files / ProgramData / 回收站等），") +
                       L10n.T("删除后可能导致系统或软件异常。\n", "Removing them could disrupt Windows or your apps.\n");
        }

        return Main!.Invoke(() => Ui.Confirm(Main, L10n.T("删除确认", "Confirm deletion"), message)) == DialogResult.Yes;
    }

    /// <summary>Writes the delete manifest and restore instructions.</summary>
    public string WriteDeleteManifest(IEnumerable<string> paths, string reason)
    {
        string manifestDirectory = System.IO.Path.Combine(Paths.DataDir, "delete-manifests");
        Directory.CreateDirectory(manifestDirectory);
        string file = System.IO.Path.Combine(manifestDirectory,
            $"delete-{DateTime.Now:yyyyMMdd-HHmmss}.txt");

        var lines = new List<string>
        {
            "DiskAtlas 删除清单（所有项目均进入 Windows 回收站）",
            "时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            "原因：" + reason,
            string.Empty,
            "恢复指引：",
            "1. 打开桌面“回收站”。",
            "2. 按“原位置”或“删除日期”排序，找到本清单中的项目。",
            "3. 右键 → 还原；也可一次选中多项后批量还原。",
            "4. 若回收站中已被再次清空，则无法通过 DiskAtlas 恢复，请使用专业数据恢复工具。",
            string.Empty,
            "操作日志：" + Paths.OperationLogFile,
            string.Empty,
            "已删除项目：",
        };
        lines.AddRange(paths);

        File.WriteAllLines(file, lines);
        return file;
    }

    public void RaiseExit()
    {
        try
        {
            try { Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; } catch { }
            try { Application.RemoveMessageFilter(_wheelBridge); } catch { }

            // Unregister the hotkey and stop the single-instance channel before the main window handle dies.
            try { UnregisterGlobalHotkey(); } catch { }
            try { InstanceChannel.Stop(); } catch { }

            ReleaseProgress();
            Tray.Dispose();
            Floating?.Dispose();
            Main?.ForceExit();
            Config.Save(Paths.ConfigFile);
            Service.StopSyncTimer();
            Service.SaveIndex();
        }
        catch
        {
        }
        finally
        {
            Environment.Exit(0);
        }
    }

    /// <summary>Directory-watch hit: coalesces per subscription for 60 s and posts to the UI thread; hits can arrive on the USN sync thread.</summary>
    private void OnWatchHit(DiskAtlas.Core.Insights.WatchSubscription subscription, DiskAtlas.Core.Insights.ChangeEvent change)
    {
        int merged;
        lock (_watchToastGate)
        {
            if (!_watchToast.TryGetValue(subscription.Path, out var state))
            {
                _watchToast[subscription.Path] = state = new WatchToastState();
            }

            state.Pending++;
            long now = Environment.TickCount64;
            if (now - state.LastToastTicks < 60_000)
            {
                return;   // Inside the throttle window: count only, no toast.
            }

            state.LastToastTicks = now;
            merged = state.Pending;
            state.Pending = 0;
        }

        string kind = change.Kind switch
        {
            DiskAtlas.Core.Insights.ChangeKind.Created => L10n.T("新建", "Created"),
            DiskAtlas.Core.Insights.ChangeKind.Deleted => L10n.T("删除", "Deleted"),
            DiskAtlas.Core.Insights.ChangeKind.Renamed => L10n.T("改名", "Renamed"),
            _ => L10n.T("修改", "Modified"),
        };
        string message = L10n.IsEnglish
            ? $"{subscription.Path}: {merged:N0} {(merged == 1 ? "change" : "changes")} in the last minute. Latest: {kind} {change.Name}"
            : $"{subscription.Path}：最近 60 秒 {merged:N0} 项变更，最近一条 {kind} {change.Name}";

        PostToUi(() =>
        {
            // Before the main window exists, count the hit but never create windows from a non-UI thread.
            if (Main is not { IsHandleCreated: true } || Main.IsDisposed)
            {
                return;
            }

            try
            {
                Floating?.IncrementNewFiles(merged);
            }
            catch
            {
            }

            ShowToast(L10n.T("监控目录有变化", "Watched folder changed"), message, L10n.T("查看监控列表", "View watches"),
                () => Main?.ShowInsightsTab("watches"),
                ToastWindow.ToastAccent.Primary, AppIcon.Target);
        });
    }


    /// <summary>True when the hotkey registration actually succeeded.</summary>
    public bool IsGlobalHotkeyRegistered => _hotkeyRegistered;

    /// <summary>Registers the spec (null unregisters). Returns null or a user-facing failure reason; on failure the old hotkey is restored.</summary>
    public string? ApplyGlobalHotkey(string? spec)
    {
        spec = (spec ?? string.Empty).Trim();
        var main = Main;
        if (main is null || main.IsDisposed)
        {
            return L10n.T("主窗口尚未创建，无法注册全局热键", "The main window is not ready. The global shortcut could not be registered.");
        }

        string previous = _registeredHotkey;
        UnregisterGlobalHotkey();

        if (spec.Length == 0)
        {
            return null;
        }

        IntPtr handle = main.Handle;
        if (HotkeySpec.TryRegister(handle, HotkeySpec.DefaultHotkeyId, spec, out string error))
        {
            _hotkeyRegistered = true;
            _registeredHotkey = spec;
            return null;
        }

        // Restores the previous hotkey so a failed attempt does not leave the user without one.
        if (previous.Length > 0 &&
            HotkeySpec.TryRegister(handle, HotkeySpec.DefaultHotkeyId, previous, out _))
        {
            _hotkeyRegistered = true;
            _registeredHotkey = previous;
        }

        return error;
    }

    /// <summary>Registers from config at startup; failures only toast.</summary>
    private void RegisterConfiguredHotkey(bool notifyOnFailure)
    {
        if (IsHeadless)
        {
            return;
        }

        string spec = Config.GlobalHotkey;
        if (string.IsNullOrWhiteSpace(spec))
        {
            return;
        }

        string? error = ApplyGlobalHotkey(spec);
        if (error is not null && notifyOnFailure)
        {
            PostToUi(() => ShowToast(L10n.T("全局快捷键未生效", "Global shortcut unavailable"),
                L10n.IsEnglish
                    ? $"{spec}: {error} Choose another shortcut in Settings → Startup & system tray."
                    : $"{spec}：{error}。可在「索引与设置 → 启动与托盘」换一个组合。",
                null, null, ToastWindow.ToastAccent.Warning, AppIcon.Warning));
        }
    }

    private void UnregisterGlobalHotkey()
    {
        if (!_hotkeyRegistered && _registeredHotkey.Length == 0)
        {
            return;
        }

        try
        {
            HotkeySpec.Unregister(Main?.Handle ?? IntPtr.Zero, HotkeySpec.DefaultHotkeyId);
        }
        catch
        {
        }

        _hotkeyRegistered = false;
        _registeredHotkey = string.Empty;
    }

    /// <summary>Hotkey command: shows the floating command palette on the cursor's monitor, falling back to the main window.</summary>
    public void ShowCommandPanel()
    {
        try
        {
            if (Config.FloatingWindowEnabled)
            {
                ShowFloating();
                if (Floating is { IsDisposed: false })
                {
                    Floating.ShowPanelAtCursor();
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warn(L10n.T("唤起命令面板失败，回退主窗口：", "Could not open Quick search. Opening the main window instead: ") + ex.Message);
        }

        ShowMain();
    }

    /// <summary>Handles a command forwarded by a second instance (already on the UI thread).</summary>
    private void HandleInstanceCommand(InstanceCommand command)
    {
        switch (command.Kind)
        {
            case InstanceCommandKind.Focus:
                ShowMain();
                break;
            case InstanceCommandKind.Search:
                ShowMain();
                Main?.ShowSearch(L10n.T("外部命令", "External command"), command.Text ?? string.Empty);
                break;
            case InstanceCommandKind.Floating:
                ShowCommandPanel();
                break;
        }
    }

    public void RefreshTray()
    {
        Tray.Refresh(Service.Paused, Floating?.Visible == true, Service.IsBusy, Service.RestrictedMode, Service.Engine.TotalNodes);
    }

    public void NotifyError(string title, string detail)
    {
        if (Main is not null && !Main.IsDisposed)
        {
            Main.BeginInvoke(() => Ui.ShowError(Main, title + Environment.NewLine + detail));
            return;
        }
        Tray.ShowError(title, detail);
    }

    public void UpdateProgress(string text, double percent) =>
        PostToUi(() => _progress?.Update(text, percent));

    protected override void Dispose(bool disposing)
    {
        if (disposing) ReleaseProgress();
        base.Dispose(disposing);
    }

    /// <summary>Corner toast without focus steal, 3.2 s, optional action button; errors still use modal dialogs.</summary>
    public void ShowToast(string title, string message, string? actionLabel = null, Action? onAction = null,
        ToastWindow.ToastAccent accent = ToastWindow.ToastAccent.Primary, AppIcon icon = AppIcon.Info)
    {
        if (Main is not null && !Main.IsDisposed && Main.InvokeRequired)
        {
            Main.BeginInvoke(() => ShowToast(title, message, actionLabel, onAction, accent, icon));
            return;
        }

        try
        {
            Control? owner = Form.ActiveForm is { IsDisposed: false } active ? active : Main;
            var toast = new ToastWindow(Theme, title, message, actionLabel, onAction, owner, accent, icon);
            toast.Show();
        }
        catch
        {
        }
    }
}

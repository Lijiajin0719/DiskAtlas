using System.Runtime.InteropServices;
using DiskAtlas.Core;

namespace DiskAtlas.UI;

/// <summary>Main window with the custom Night caption; native sizing, system menu, taskbar and snapping stay intact.</summary>
public sealed class MainForm : Form
{
    private readonly AppShell _shell;

    private readonly SidebarNav _sidebar;
    private readonly NightTitleBar _nightCaption;
    private bool _trackingCaptionMax;
    protected override bool ShowWithoutActivation =>
        Environment.GetEnvironmentVariable("QUICKFIND_UI_HEADLESS") == "1" || base.ShowWithoutActivation;
    private readonly System.Windows.Forms.Timer _quietTimer = new();
    private bool _dpiPending;
    private DragSurface? _drag;
    private IntPtr _dragDpi;
    // For a caption move keep the captured frame at its real pixel size. Resizing it
    // inside WM_DPICHANGED would recursively reposition every child window on each
    // crossing. Native border sizing, snap and programmatic DPI changes stay live.
    private bool _moveRescaled, _inMoveSize, _liveResize;
    private bool _liveDpi;
    private int _frameDepth;
    private FrameRect _moveTarget, _moveOrigin;

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetWindowRect(IntPtr hwnd, out FrameRect rect);

    private FrameRect DragEndBounds(int dpi)
    {
        var rect = new FrameRect { Left = Left, Top = Top, Right = Right, Bottom = Bottom };
        if (_moveRescaled || _moveTarget.Right <= _moveTarget.Left || _moveTarget.Bottom <= _moveTarget.Top ||
            WindowState != FormWindowState.Normal || DeviceDpi <= 0 ||
            Width != _moveOrigin.Right - _moveOrigin.Left || Height != _moveOrigin.Bottom - _moveOrigin.Top)
            return rect; // a snap/maximize or an explicit size request wins over a stale suggestion

        // Continue from the latest native position, not the point where we crossed.
        // Derive dimensions from the unscaled preview so A -> B -> A -> B can't
        // accumulate rounding or scale an already scaled rectangle a second time.
        int width = Math.Max(1, (int)Math.Round(Width * (double)dpi / DeviceDpi));
        int height = Math.Max(1, (int)Math.Round(Height * (double)dpi / DeviceDpi));
        int left = Left + _moveTarget.Left - _moveOrigin.Left;
        int top = Top + _moveTarget.Top - _moveOrigin.Top;
        var target = new Rectangle(left, top, width, height);
        var destination = Screen.FromHandle(Handle);
        if (Screen.FromRectangle(target).DeviceName != destination.DeviceName)
        {
            // A partially straddling window must not immediately bounce back to
            // the source monitor when its final physical size is committed.
            left = Left + (Width - width) / 2;
            top = Top + (Height - height) / 2;
        }
        return new FrameRect { Left = left, Top = top, Right = left + width, Bottom = top + height };
    }
    private readonly List<NativeWindow> _beforeDpi = new();
    private readonly List<NativeWindow> _afterDpi = new();

    private static void NotifyDpi(List<NativeWindow> targets, int message, IntPtr dpi)
    {
        foreach (var child in targets)
            if (child.Handle != IntPtr.Zero)
                Native.Win32.SendMessage(child.Handle, message, dpi, IntPtr.Zero);
    }

    private readonly WorkspacePanel _workspace = new() { Dock = DockStyle.Fill };
    private readonly Panel _host = new();
    private readonly AppStatusBar _status = new();
    private readonly NoticeBar _banner = new();
    private int _pageGeneration;

    private Control? _activePage;

    private readonly SearchPage _searchPage;
    private readonly RecentPage _recentPage;
    private readonly StatsPage _statsPage;
    private readonly CleanupPage _cleanupPage;
    private readonly DuplicatesPage _duplicatesPage;
    private readonly InsightsPage _insightsPage;
    private readonly SettingsPage _settingsPage;
    private readonly LogPage _logPage;
    private readonly FullTextPage _fullTextPage;
    private AgentStoragePage? _agentStoragePage;
    private BackgroundPage? _backgroundPage;

    private bool _allowClose;
    private bool _bannerDismissed;
    private bool _refreshOwed;
    private bool _startupReadyObserved;
    private bool _searchRefreshOwed;
    private DateTime _lastAutoRefreshUtc = DateTime.MinValue;

    // Global hotkey debounce: rapid repeats trigger a single invocation.
    private long _lastHotkeyTick;

    /// <summary>Raised when the main window first becomes visible (AppShell creates the floating ball).</summary>
    public event Action? MainWindowShown;

    private readonly Dictionary<string,(PageStatusLabel Source,AppIcon Icon)> _pageInfo=new();
    private void RegisterPageInfo(string key,PageStatusLabel source,AppIcon icon,bool hideContainer=false){
        if(hideContainer&&source.Parent is {} host)host.Visible=false;else source.Visible=false;
        _pageInfo[key]=(source,icon);
    }
    private void SelectPageInfo(string route){
        _pageInfo.TryGetValue(route,out var page);
        _status.BindPage(page.Source,page.Icon);
    }

    public MainForm(AppShell shell)
    {
        _shell = shell;

        // Keep native sizable/system-menu styles; WM_NCCALCSIZE moves the caption into the client area.
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = true;
        MaximizeBox = true;
        ControlBox = true;
        ShowIcon = true;
        Icon = Ui.AppIcon();

        Text = "DiskAtlas";
        SyncDpi();
        Size = PreferredWindowSize();
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        DoubleBuffered = true;
        Padding = Padding.Empty; // the resize hit zone overlays the client, not its layout
        Font = shell.Theme.FontBody;
        BackColor = shell.Theme.Background;

        _searchPage = new SearchPage(shell);
        _recentPage = new RecentPage(shell);
        _statsPage = new StatsPage(shell);
        _cleanupPage = new CleanupPage(shell);
        _duplicatesPage = new DuplicatesPage(shell);
        _insightsPage = new InsightsPage(shell, text =>
        {
            ShowPage("search");
            _searchPage.SetQueryText(text);
            _searchPage.FocusSearch();
        });
        _settingsPage = new SettingsPage(shell);
        _logPage = new LogPage(shell);
        _fullTextPage = new FullTextPage(shell);

        // Align text measurement with the monitor DPI; at 150% unscaled values come out a third too small.
        SyncDpi();

        _sidebar = new SidebarNav(shell, ShowPage);
        _nightCaption = new NightTitleBar(this, shell);

        // Silent mode: every 30 s check for a fullscreen app and pause background indexing; search is unaffected.
        _quietTimer.Interval = 30_000;
        _quietTimer.Tick += (_, _) => UpdateQuietMode();
        _quietTimer.Start();
        VisibleChanged += (_,_) =>
        {
            _status.SetMemorySampling(Visible && WindowState != FormWindowState.Minimized);
            ResumeDeferredRefresh();
        };
        ResizeEnd += (_,_) => ResumeDeferredRefresh();

        BuildLayout();
        RegisterPageInfo("search",_searchPage.PageSummary,AppIcon.Search);
        RegisterPageInfo("recent",_recentPage.PageSummary,AppIcon.Clock);
        RegisterPageInfo("duplicates",_duplicatesPage.PageSummary,AppIcon.Copy);
        RegisterPageInfo("cleanup",_cleanupPage.PageSummary,AppIcon.Broom);
        RegisterPageInfo("stats",_statsPage.PageSummary,AppIcon.Chart);
        RegisterPageInfo("insight",_insightsPage.PageSummary,AppIcon.Target,true);
        _edgeRelay = new EdgeRelay(this);
        ApplyTheme();
        ShowPage("search");

        _shell.Service.PhaseChanged += OnPhaseChanged;
        _shell.Service.Problem += OnProblem;
        _shell.Service.Changed += OnChanged;

        UpdateTitle();
    }

    private void UpdateTitle()
    {
        string mode = _shell.Service.RestrictedMode ? L10n.T("受限模式", "Restricted mode") : L10n.T("完整模式", "Full mode");
        Text = $"DiskAtlas — {mode}";
    }

    /// <summary>Initial size is 78% of the work area; fixed pixels overflow once point-based fonts scale at 150%.</summary>
    private static Size PreferredWindowSize()
    {
        var work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1600, 1000);
        int maxW = Math.Max(900, work.Width - 60);
        int maxH = Math.Max(600, work.Height - 60);
        int w = (int)Math.Round(work.Width * 0.78);
        int h = (int)Math.Round(work.Height * 0.78);
        return new Size(Math.Clamp(w, Math.Min(1000, maxW), Math.Min(1980, maxW)),
            Math.Clamp(h, Math.Min(640, maxH), Math.Min(1260, maxH)));
    }

    private void BuildLayout()
    {
        _banner.Dock = DockStyle.Top;
        _banner.Visible = false;
        _banner.CloseRequested += () =>
        {
            _bannerDismissed = true;
            _banner.Visible = false;
        };

        _host.Dock = DockStyle.Fill;
        _host.Padding = new Padding(0);
        _host.BackColor = _shell.Theme.Background;

        AddPage(_host, _searchPage);
        AddPage(_host, _recentPage);
        AddPage(_host, _statsPage);
        AddPage(_host, _cleanupPage);
        AddPage(_host, _duplicatesPage);
        AddPage(_host, _insightsPage);
        AddPage(_host, _settingsPage);
        AddPage(_host, _logPage);
        AddPage(_host, _fullTextPage);


        _status.Dock = DockStyle.Bottom;

        // Buffer only the workspace during navigation drag, not the frame or status bar.
        _workspace.Controls.Add(_host);
        _workspace.Controls.Add(_sidebar);
        Controls.Add(_workspace);
        Controls.Add(_status);
        Controls.Add(_banner);
        Controls.Add(_nightCaption);

        KeyDown += OnKeyDown;
        FormClosing += (_, e) =>
        {
            // Save geometry before minimize/close to tray (restore bounds when maximized).
            PersistWindowGeometry();

            if (e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing)
            {
                _shell.StopForWindowsShutdown();
                return;
            }

            if (e.CloseReason == CloseReason.ApplicationExitCall)
            {
                return;
            }

            if (!_allowClose && e.CloseReason == CloseReason.UserClosing && _shell.Config.MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
                _shell.Tray.ShowBalloon(L10n.T("DiskAtlas 仍在运行", "DiskAtlas is still running"), L10n.T("主窗口已最小化到托盘，双击托盘图标可恢复。", "Double-click the DiskAtlas icon in the system tray to reopen the window."));
                return;
            }

            if (!_allowClose)
            {
                e.Cancel = true;
                _shell.RaiseExit();
            }
        };

        // Persists geometry once when a user resize ends, not per pixel.
        ResizeEnd += (_, _) => PersistWindowGeometry();
    }

    private static void AddPage(Panel parent, Control page)
    {
        page.Visible = false;
        page.Parent = parent;
        page.Dock = DockStyle.Fill;
    }

    /// <summary>Pages whose fonts still belong to the DPI they were last themed at; themed on first show.</summary>
    private readonly HashSet<Control> _themeDirty = new();

    public void ApplyTheme()
    {
        ApplyChromeTheme();
        foreach (Control page in _host.Controls)
        {
            ApplyPageTheme(page);
        }

        _themeDirty.Clear();
        Invalidate(true);
    }

    private static void ApplyPageTheme(Control page)
    {
        switch (page)
        {
            case ResultGridPage resultGrid: resultGrid.ApplyTheme(); break;
            case StatsPage stats: stats.ApplyTheme(); break;
            case CleanupPage cleanup: cleanup.ApplyTheme(); break;
            case DuplicatesPage duplicates: duplicates.ApplyTheme(); break;
            case InsightsPage insights: insights.ApplyTheme(); break;
            case SettingsPage settings: settings.ApplyTheme(); break;
            case LogPage log: log.ApplyTheme(); break;
            case AgentStoragePage agents: agents.ApplyTheme(); break;
            case BackgroundPage background: background.ApplyTheme(); break;
            case FullTextPage fullText: fullText.ApplyTheme(); break;
        }
    }

    private void ApplyChromeTheme()
    {
        var theme = _shell.Theme;

        BackColor = theme.Background;
        ForeColor = theme.TextPrimary;
        Font = theme.FontBody;
        _workspace.BackColor = _host.BackColor = theme.Background;

        _sidebar.ApplyTheme();
        _nightCaption.RefreshChrome();
        if (Padding != Padding.Empty) Padding = Padding.Empty;

        _banner.Invalidate();
        _status.Invalidate();

        theme.ApplyFormWindowAttributes(this);
        UpdateTitle();
    }

    /// <summary>A DPI change recreated every theme font. Re-theming all eight pages took most of a second,
    /// and only the page on screen is visible, so the others are themed when they are next shown.</summary>
    private void ApplyThemeAfterDpiChange()
    {
        ApplyChromeTheme();
        foreach (Control page in _host.Controls)
        {
            if (ReferenceEquals(page, _activePage))
            {
                ApplyPageTheme(page);
            }
            else
            {
                _themeDirty.Add(page);
            }
        }

        Invalidate(true);
    }


    /// <summary>Pauses indexing while a fullscreen app is detected and restores it afterwards.</summary>
    private void UpdateQuietMode()
    {
        try
        {
            bool quiet = DiskAtlas.Core.Insights.FocusGuard.IsQuiet;
            if (_shell.Service.QuietPaused != quiet)
            {
                _shell.Service.SetQuietPause(quiet);
                _shell.RefreshTray();
            }
        }
        catch
        {
            // Any detection failure counts as normal; never stop indexing over a P/Invoke error.
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Space && _activePage is ResultGridPage gridPage && gridPage.TryPreviewCurrent())
        {
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    public void ShowPage(string key)
    {
        if (key is not ("agents" or "background"))
            _shell.Service.Touch();

        // Reset the geometry-transition counter; a stale freeze flag would leave the new page's columns undraggable.
        Ui.ResetColumnTransitions();
        int generation = ++_pageGeneration;

        SwapPage(key);

        Defer(() =>
        {
            if (generation != _pageGeneration || _sidebar.ActiveKey != key || IsDisposed)
            {
                return; // Switched away in the meantime; drop this load.
            }

            switch (key)
            {
                case "search":
                    if (_searchRefreshOwed)
                    {
                        _lastAutoRefreshUtc = DateTime.MinValue;
                        RefreshActivePage();
                    }
                    break;
                case "recent":
                    _recentPage.StartRefresh();
                    break;
                case "stats":
                    _statsPage.RefreshIfStale();
                    break;
                case "cleanup":
                    _cleanupPage.RefreshIfStale();
                    break;
                case "duplicates":
                    break;
                case "settings":
                    _settingsPage.ReloadVolumes();
                    break;
                case "log":
                    _logPage.RefreshNow();
                    break;
                case "fulltext":
                    _fullTextPage.OnShown();
                    break;
            }
        });
    }

    private void SwapPage(string key)
    {
        EnsureUtilityPage(key);
        Control? target = null;
        foreach (Control page in _host.Controls)
        {
            if (KeyOf(page) == key)
            {
                target = page;
                break;
            }
        }

        if (target is not null && !ReferenceEquals(target, _activePage))
        {
            if (_activePage is SearchPage)
            {
                // The suggestion layer belongs to the search page; it must not come back with the next visit.
                _searchPage.HideSuggestions();
            }

            if (_activePage is ResultGridPage leaving)
            {
                // A hovering cell tip is a top-level window; it would stay over the incoming page.
                leaving.DismissCellTip();
            }

            var previous = _activePage;
            _activePage = target;

            // A page left unthemed by a DPI change gets its fonts before it is measured, not while visible.
            if (_themeDirty.Remove(target))
            {
                ApplyPageTheme(target);
            }

            // Keep the outgoing surface covered until the incoming page fills the host.
            target.Bounds = _host.ClientRectangle;
            target.BringToFront();
            target.Visible = true;
            if (previous != null) previous.Visible = false;
            target.Invalidate(true);

            switch (key)
            {
                case "duplicates":
                    _duplicatesPage.EnsureAutoScan();
                    break;
                case "insight":
                    _insightsPage.EnsureLoaded();
                    break;
            }
        }

        if (key == "search")
        {
            _searchPage.FocusSearch();
        }

        // Stop Recent's auto-refresh timer on leaving, so it does not query every 3 s in the background.
        if (key != "recent")
        {
            _recentPage.StopRefresh();
        }

        _sidebar.ActiveKey = key;
        SelectPageInfo(key);

    }

    private void EnsureUtilityPage(string key)
    {
        Control? page = key switch
        {
            "agents" when _agentStoragePage is null => _agentStoragePage = new AgentStoragePage(_shell),
            "background" when _backgroundPage is null => _backgroundPage = new BackgroundPage(_shell),
            _ => null,
        };
        if (page is null) return;

        AddPage(_host, page);
        ApplyPageTheme(page);
    }

    /// <summary>Opens the Insights page on a given view (keys in InsightsPage.ShowTab).</summary>
    public void ShowInsightsTab(string key)
    {
        ShowPage("insight");
        _insightsPage.ShowTab(key);
    }

    private void Defer(Action action)
    {
        if (!IsHandleCreated)
        {
            action();
            return;
        }

        BeginInvoke(action);
    }

    private static string KeyOf(Control page) => page switch
    {
        SearchPage => "search",
        RecentPage => "recent",
        StatsPage => "stats",
        CleanupPage => "cleanup",
        DuplicatesPage => "duplicates",
        InsightsPage => "insight",
        SettingsPage => "settings",
        LogPage => "log",
        AgentStoragePage => "agents",
        BackgroundPage => "background",
        FullTextPage => "fulltext",
        _ => string.Empty,
    };

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Control && (e.KeyCode == Keys.K || e.KeyCode == Keys.F))
        {
            ShowPage("search");
            // Shortcut means the user wants the search box; expand history when it is empty.
            _searchPage.FocusSearchFromUser();
            e.Handled = true;
            e.SuppressKeyPress = true;
        }
        else if (e.Control && e.KeyCode == Keys.Oemcomma)
        {
            ShowPage("settings");
            e.Handled = true;
            e.SuppressKeyPress = true;
        }
        else if (e.Control && e.KeyCode == Keys.Q)
        {
            _shell.RaiseExit();
            e.Handled = true;
        }
        else if (e.Control && e.KeyCode >= Keys.D1 && e.KeyCode <= Keys.D8)
        {
            string[] pages = { "search", "recent", "stats", "cleanup", "duplicates", "insight", "settings", "log" };
            ShowPage(pages[e.KeyCode - Keys.D1]);
            e.Handled = true;
        }
        else if (e.Modifiers == Keys.Control && e.KeyCode is Keys.D9 or Keys.D0)
        {
            ShowPage(e.KeyCode == Keys.D9 ? "agents" : "background");
            e.Handled = e.SuppressKeyPress = true;
        }
        else if (e.Control && e.Shift && e.KeyCode == Keys.E)
        {
            // Export lives on a shortcut, not a toolbar button, to keep the search box wide at 1024px;
            // the row menu has the same entry.
            if (_sidebar.ActiveKey == "recent")
            {
                _recentPage.ExportAllResults();
            }
            else
            {
                ShowPage("search");
                _searchPage.ExportAllResults();
            }
            e.Handled = true;
            e.SuppressKeyPress = true;
        }
        else if (e.Control && e.Shift && e.KeyCode == Keys.R)
        {
            _shell.Rebuild();
            e.Handled = true;
        }
        else if (e.Control && e.Shift && e.KeyCode == Keys.B)
        {
            _shell.ToggleFloating();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.F5)
        {
            switch (_activePage)
            {
                case AgentStoragePage agents:
                    agents.RefreshNow();
                    break;
                case BackgroundPage background:
                    background.RefreshNow();
                    break;
                default:
                    _shell.Service.RequestSync();
                    UpdateStatus(L10n.T("正在后台同步索引增量…", "Syncing index changes in the background…"), _shell.Service.Phase);
                    break;
            }
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.F1 || (e.Shift && e.KeyCode == Keys.OemQuestion))
        {
            HotkeyHelpOverlay.Toggle(this);
            e.Handled = true;
            e.SuppressKeyPress = true;
        }
        else if (e.KeyCode == Keys.Escape)
        {
            // Esc exits one layer at a time: popup, then input, then back to search.
            if (CloseTopOverlay())
            {
                e.Handled = true;
            }
            else if (_sidebar.ActiveKey == "search" && _searchPage.TryClearInput())
            {
                e.Handled = true;
            }
            else if (ClearFocusedTextInput())
            {
                e.Handled = true;
            }
            else if (_sidebar.ActiveKey != "search")
            {
                ShowPage("search");
                e.Handled = true;
            }
        }
    }

    /// <summary>Esc layer one: close the topmost self-drawn overlay; each overlay handles Esc when focused, this is the fallback.</summary>
    private static bool CloseTopOverlay()
    {
        if (HotkeyHelpOverlay.CloseIfOpen())
        {
            return true;
        }

        for (int i = Application.OpenForms.Count - 1; i >= 0; i--)
        {
            var form = Application.OpenForms[i];
            if (form is { IsDisposed: false, Visible: true } and (QuickLookOverlay or CalendarPopup))
            {
                form.Close();
                return true;
            }
        }

        return false;
    }

    /// <summary>Esc layer two on non-search pages: clear the focused non-empty edit box.</summary>
    private bool ClearFocusedTextInput()
    {
        if (ActiveControl is TextBoxBase { ReadOnly: false } box && box.TextLength > 0)
        {
            box.Text = string.Empty;
            return true;
        }

        return false;
    }

    private void OnPhaseChanged(IndexPhase phase, string status)
    {
        // PhaseChanged fires on index or thread-pool threads but touches real controls; marshal or the UI can deadlock.
        if (InvokeRequired)
        {
            try
            {
                if (IsHandleCreated && !IsDisposed)
                {
                    BeginInvoke(() => OnPhaseChanged(phase, status));
                }
            }
            catch
            {
            }
            return;
        }

        if (IsDisposed)
        {
            return;
        }

        string activity = IndexActivityFormat.Describe(phase, _shell.Service.Activity);
        _status.Update(
            activity.Length == 0 ? status : status + " · " + activity,
            phase,
            _shell.Service.Engine.TotalNodes,
            _shell.Service.RestrictedMode,
            _shell.Service.Paused);

        _sidebar.RefreshStatus();
        UpdateBanner();
    }

    private void UpdateBanner()
    {
        if (_bannerDismissed)
        {
            _banner.Visible = false;
            return;
        }

        bool restricted = _shell.Service.RestrictedMode;
        _banner.Visible = restricted;
        if (!restricted)
        {
            return;
        }

        _banner.Notice =
            L10n.T("受限模式：未取得管理员权限，仅索引用户目录与手动添加的目录。右键 DiskAtlas.exe →“以管理员身份运行”可启用全盘 MFT/USN 极速索引。", "Restricted mode indexes your profile and added folders. Run DiskAtlas as administrator to index all NTFS drives.");
        _banner.Invalidate();
    }

    private void OnChanged()
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(ApplyIndexChange); }
            catch (InvalidOperationException) { }
            return;
        }

        ApplyIndexChange();
    }

    private void ApplyIndexChange()
    {
        if (IsDisposed || Disposing) return;
        _statsPage.RefreshIfStale();
        var service = _shell.Service;
        OnPhaseChanged(service.Phase, service.Status);
        if (service.IndexLoaded && !_startupReadyObserved)
        {
            _startupReadyObserved = true;
            _insightsPage.OnIndexChanged();
            _lastAutoRefreshUtc = DateTime.MinValue;
            if (Visible && WindowState != FormWindowState.Minimized && _sidebar.ActiveKey == "cleanup")
                _cleanupPage.RefreshIfStale();
        }
        RefreshActivePage();
    }

    /// <summary>Refresh after index changes: visible page only, throttled to once per 2 s.</summary>
    private void ResumeDeferredRefresh()
    {
        if (_refreshOwed && Visible && WindowState!=FormWindowState.Minimized && !_inMoveSize)
        {
            _refreshOwed=false;
            _lastAutoRefreshUtc=DateTime.MinValue;
            Defer(RefreshActivePage);
        }
    }

    private void RefreshActivePage()
    {
        if (!Visible || WindowState==FormWindowState.Minimized || _inMoveSize)
        {
            _refreshOwed=true;
            return;
        }
        if (_sidebar.ActiveKey != "search")
        {
            _searchRefreshOwed = true;
            return;
        }

        var now = DateTime.UtcNow;
        if (now - _lastAutoRefreshUtc < TimeSpan.FromSeconds(2))
        {
            return;
        }

        _lastAutoRefreshUtc = now;
        _searchRefreshOwed = false;
        _searchPage.RefreshAfterIndexChange();
    }

    private void OnProblem(string title, string detail)
    {
        void Notify()
        {
            if (!_shell.Service.ExitDrain)
                Ui.ShowError(this, title + Environment.NewLine + detail);
        }
        if (InvokeRequired) BeginInvoke((Action)Notify);
        else Notify();
    }

    public void UpdateStatus(string text, IndexPhase phase = IndexPhase.Idle)
    {
        _status.Update(text, phase, _shell.Service.Engine.TotalNodes,
            _shell.Service.RestrictedMode, _shell.Service.Paused);
        _sidebar.RefreshStatus();
    }

    internal void RefreshFullTextTypeChoices() => _fullTextPage.RefreshTypeChoices();

    /// <summary>Re-runs the visible page's query with the latest config.</summary>
    public void RefreshVisiblePages()
    {
        switch (_sidebar.ActiveKey)
        {
            case "search":
                _searchPage.RefreshNow();
                break;
            case "recent":
                _recentPage.RefreshNow();
                break;
            case "fulltext":
                _fullTextPage.RefreshIfVisible();
                break;
        }
    }

    public void ShowSearch(string title, string query)
    {
        ShowPage("search");
        _searchPage.SetQueryText(query);
    }

    internal void ShowFullTextSearch(string query)
    {
        ShowPage("fulltext");
        _fullTextPage.SearchFromFloating(query);
    }

    /// <summary>Switches to search and focuses the box as a user would (empty box expands history); used by onboarding.</summary>
    public void FocusSearchFromUser()
    {
        ShowPage("search");
        _searchPage.FocusSearchFromUser();
    }

    public void OnIndexingCompleted()
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(OnIndexingCompleted); }
            catch (InvalidOperationException) { }
            return;
        }

        if (!_shell.Service.IndexLoaded) _insightsPage.OnIndexChanged();
        _fullTextPage.OnFileIndexCompleted();
        UpdateTitle();
    }

    /// <summary>UI visible: present the already loaded index without waiting for the build.</summary>
    public void OnReady()
    {
        UpdateTitle();
        UpdateBanner();
        _searchPage.RefreshNow();
        OnPhaseChanged(_shell.Service.Phase, _shell.Service.Status);
    }

    internal void SaveWindowSettingsForExit()
    {
        PersistWindowGeometry();
        _searchPage.SaveColumnLayout();
        _settingsPage.SaveSettings();
    }

    public void ForceExit()
    {
        _allowClose = true;
        Close();
    }

    /// <summary>Pushes monitor DPI into text measurement, theme fonts and minimum size; WinForms only updates
    /// DeviceDpi and the window rect on a monitor change.</summary>
    private void SyncDpi()
    {
        int dpi = DeviceDpi > 0 ? DeviceDpi : 96;
        TextMetrics.SetDpi(dpi);
        Theme.SetDpi(dpi);
        var minimum = MinimumAtDpi(dpi);
        // On the upward transition WinForms raises DpiChanged before it applies
        // the suggested bounds. Growing to MinimumSize now would resize the frame
        // twice. A smaller minimum, however, must be in place before shrinking.
        if (_dragDpi == IntPtr.Zero || (minimum.Width <= Width && minimum.Height <= Height))
            MinimumSize = minimum;
    }

    private static Size MinimumAtDpi(int dpi) => new(
        (int)Math.Round(1000 * dpi / Theme.BaseDpi),
        (int)Math.Round(640 * dpi / Theme.BaseDpi));

    /// <summary>On a DPI change: drop measurement caches and re-layout by content.</summary>
    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        SyncDpi();
        if (_dpiPending || IsDisposed || !IsHandleCreated) return;
        _dpiPending = true;
        BeginInvoke(() =>
        {
            if (!_dpiPending) return;
            _dpiPending = false;
            try { if (!IsDisposed) ApplyThemeAfterDpiChange(); }
            finally { EndLiveDpi(); }
        });
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        // The saved rect may be on a monitor with another scale; align once before the first show.
        SyncDpi();
        ApplyTheme();
        OnReady();
        MainWindowShown?.Invoke();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _shell.Service.PhaseChanged -= OnPhaseChanged;
        _shell.Service.Problem -= OnProblem;
        _shell.Service.Changed -= OnChanged;
        _quietTimer.Stop();
        _quietTimer.Dispose();
        base.OnFormClosed(e);
    }

    private readonly EdgeRelay? _edgeRelay;
    private FormWindowState _captionState = FormWindowState.Normal;
    private int FrameInset => WindowState != FormWindowState.Normal ? 0
        : Math.Max(4,(int)Math.Round(5 * Math.Max(96,DeviceDpi)/96d));

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        _drag?.FitViewport(ClientSize);
        _status?.SetMemorySampling(Visible && WindowState != FormWindowState.Minimized);
        if (_nightCaption is null || WindowState==FormWindowState.Minimized) return;
        if(_captionState!=WindowState){_captionState=WindowState;_nightCaption.RefreshChrome(); ResumeDeferredRefresh();}
    }

    // Children are separate native HWNDs, so the mouse can hit a child before the form. Pass
    // through only the resize pixels; no painted strips or manual drag loop are needed.
    private sealed class EdgeRelay : IDisposable
    {
        private readonly MainForm _form;
        private readonly Dictionary<Control,EdgeWindow> _windows=new();
        private readonly HashSet<Control> _watched=new();
        internal EdgeRelay(MainForm form){_form=form;Watch(form);}
        private void Watch(Control c)
        {
            if(!_watched.Add(c))return;
            c.ControlAdded+=Added;c.ControlRemoved+=Removed;
            if(c!=_form)
            {
                c.HandleCreated+=Created;c.HandleDestroyed+=Destroyed;
                if(c.IsHandleCreated)Hook(c);
            }
            foreach(Control child in c.Controls)Watch(child);
        }
        private void Added(object? sender,ControlEventArgs e){if(e.Control is {} c)Watch(c);}
        private void Removed(object? sender,ControlEventArgs e){if(e.Control is {} c)Drop(c);}
        private void Created(object? sender,EventArgs e){if(sender is Control c)Hook(c);}
        private void Destroyed(object? sender,EventArgs e){if(sender is Control c)Unhook(c);}
        private void Hook(Control c)
        {
            if(_windows.ContainsKey(c))return;
            var w=new EdgeWindow(_form);w.AssignHandle(c.Handle);_windows.Add(c,w);
        }
        private void Unhook(Control c)
        {
            if(_windows.Remove(c,out var w)&&w.Handle!=IntPtr.Zero)w.ReleaseHandle();
        }
        private void Drop(Control c)
        {
            if(!_watched.Remove(c))return;
            c.ControlAdded-=Added;c.ControlRemoved-=Removed;
            c.HandleCreated-=Created;c.HandleDestroyed-=Destroyed;Unhook(c);
            foreach(Control child in c.Controls)Drop(child);
        }
        public void Dispose(){foreach(var c in _watched.ToArray())Drop(c);}
        private sealed class EdgeWindow(MainForm form) : NativeWindow
        {
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0f && form._workspace.Buffering && PaintSearchHint(m.HWnd)) return;
                // The native loop can cross a boundary many times. Preserve Windows'
                // child notification order, but only run the final scale transition.
                if (form._drag != null && m.Msg is 0x02E2 or 0x02E3)
                {
                    var order = m.Msg == 0x02E2 ? form._beforeDpi : form._afterDpi;
                    if (m.Msg == 0x02E2 && form._afterDpi.Count != 0)
                    {
                        form._beforeDpi.Clear();
                        form._afterDpi.Clear();
                    }
                    order.Add(this);
                    m.Result = IntPtr.Zero;
                    return;
                }
                if(m.Msg==0x84 && form.IsHandleCreated && form.WindowState==FormWindowState.Normal
                    && form.ResizeHit(form.PointToClient(MessagePoint(m.LParam)))!=0)
                {m.Result=(IntPtr)(-1);return;} // HTTRANSPARENT: let the same-thread parent resolve the edge
                base.WndProc(ref m);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if(disposing)_edgeRelay?.Dispose();
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint {public int X,Y;}
    [DllImport("user32.dll",ExactSpelling=true)] private static extern bool IsZoomed(IntPtr hwnd);
    [StructLayout(LayoutKind.Sequential)] private struct FrameRect {public int Left,Top,Right,Bottom;}
    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack;
    }

    private static Point MessagePoint(IntPtr packed)
    {
        long xy=packed.ToInt64();
        return new Point(unchecked((short)xy),unchecked((short)(xy>>16)));
    }

    private int ResizeHit(Point p)
    {
        if(!ClientRectangle.Contains(p))return 0;
        int grip=FrameInset;
        if(grip>0)
        {
            bool l=p.X<grip, r=p.X>=ClientSize.Width-grip;
            bool t=p.Y<grip, b=p.Y>=ClientSize.Height-grip;
            if(t && l)return 13; if(t && r)return 14; if(b && l)return 16; if(b && r)return 17;
            if(t)return 12; if(b)return 15; if(l)return 10; if(r)return 11;
        }
        return 0;
    }

    private int HitFrame(Point p)
    {
        int edge=ResizeHit(p);
        if(edge!=0)return edge;
        if (_nightCaption!=null && _nightCaption.Bounds.Contains(p))
        {
            var captionPoint=new Point(p.X-_nightCaption.Left,p.Y-_nightCaption.Top);
            // Returning HTMAXBUTTON also enables the system Windows 11 snap layout flyout.
            if(_nightCaption.IsMaxPoint(captionPoint))return 9;
            return 2; // HTCAPTION: native drag, drag-to-restore, double-click and system menu.
        }
        return 1; // HTCLIENT
    }

    [DllImport("user32.dll", ExactSpelling=true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    private bool HandleNightFrame(ref Message m)
    {
        switch(m.Msg)
        {
            case 0x83: // WM_NCCALCSIZE: draw flush in normal state; keep invisible max borders non-client.
                if(m.LParam!=IntPtr.Zero && IsZoomed(m.HWnd))
                {
                    // Both RECT and NCCALCSIZE_PARAMS begin with the proposed screen-space RECT; a maximized
                    // thick frame can extend past the monitor and must not move or clip the content.
                    var r=Marshal.PtrToStructure<FrameRect>(m.LParam);
                    var work=Screen.FromHandle(m.HWnd).WorkingArea;
                    r.Left=Math.Max(r.Left,work.Left);r.Top=Math.Max(r.Top,work.Top);
                    r.Right=Math.Min(r.Right,work.Right);r.Bottom=Math.Min(r.Bottom,work.Bottom);
                    if(r.Right>r.Left && r.Bottom>r.Top)Marshal.StructureToPtr(r,m.LParam,false);
                }
                m.Result=IntPtr.Zero;return true;
            case 0x24: // WM_GETMINMAXINFO: monitor-relative maximum, respecting all taskbar edges.
                base.WndProc(ref m);
                if(m.LParam!=IntPtr.Zero)
                {
                    var info=Marshal.PtrToStructure<MinMaxInfo>(m.LParam);
                    var screen=Screen.FromHandle(m.HWnd);
                    var work=screen.WorkingArea;var monitor=screen.Bounds;
                    info.MaxPosition.X=work.Left-monitor.Left;info.MaxPosition.Y=work.Top-monitor.Top;
                    info.MaxSize.X=work.Width;info.MaxSize.Y=work.Height;
                    if(info.MinTrack.X>0)info.MinTrack.X=Math.Min(info.MinTrack.X,work.Width);
                    if(info.MinTrack.Y>0)info.MinTrack.Y=Math.Min(info.MinTrack.Y,work.Height);
                    Marshal.StructureToPtr(info,m.LParam,false);
                }
                return true;
            case 0x84: // WM_NCHITTEST - decode signed screen coordinates (left/top of primary is negative).
                int hit=HitFrame(PointToClient(MessagePoint(m.LParam)));
                _nightCaption?.TrackMax(hit==9);
                m.Result=(IntPtr)hit;return true;
            case 0xA1 when (long)m.WParam==9: // non-client maximize button press
                _trackingCaptionMax=true;Capture=true;m.Result=IntPtr.Zero;return true;
            case 0x202 when _trackingCaptionMax: // captured WM_LBUTTONUP uses client coordinates
            case 0xA2 when _trackingCaptionMax:
                var point=MessagePoint(m.LParam);
                if(m.Msg==0xA2)point=PointToClient(point);
                _trackingCaptionMax=false;Capture=false;
                if(HitFrame(point)==9)
                    WindowState=WindowState==FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
                _nightCaption?.RefreshChrome();m.Result=IntPtr.Zero;return true;
            case 0x215: // WM_CAPTURECHANGED: cancelled press must not maximize on a later click.
                _trackingCaptionMax=false;break;
            case 0x2A2: // WM_NCMOUSELEAVE
                _nightCaption?.TrackMax(false);break;
        }
        return false;
    }


    /// <summary>Global hotkey handler. MOD_NOREPEAT only blocks held-key repeats; a 350 ms debounce covers double taps.</summary>
    protected override void WndProc(ref Message m)
    {
        // Refresh only the currently visible scope; this notification does not index drives.
        if (m.Msg == 0x0219 && _fullTextPage is { Visible: true, IsDisposed: false } page && IsHandleCreated)
            BeginInvoke((Action)(() => { if (!page.IsDisposed && page.Visible) page.RefreshDriveScope(); }));

        if (m.Msg == 0x0047 && _liveResize) // WM_WINDOWPOSCHANGED
        {
            BeginFrame();
            try { base.WndProc(ref m); }
            finally { EndFrame(); }
            return;
        }
        if (m.Msg == 0x02E0 && _liveResize && m.LParam != IntPtr.Zero)
        {
            // Merge parent and child DPI layout into this turn of the message pump.
            if (!_liveDpi)
            {
                _liveDpi = true;
                SuspendLayout();
                Ui.SuspendLayoutRecursive(_host);
            }
            try { base.WndProc(ref m); }
            finally { if (!_dpiPending) EndLiveDpi(); }
            return;
        }
        if (m.Msg == 0x0231 && Visible) // WM_ENTERSIZEMOVE
        {
            _inMoveSize = true;
            _liveResize = false;
            _shell.Service.Touch();
            if (_activePage is ResultGridPage grid) grid.DismissCellTip();
            _searchPage.HideSuggestions();
        }
        else if (m.Msg == 0x0214 && _inMoveSize) // WM_SIZING
        {
            _liveResize = true;
            FinishMovePreview();
        }
        else if (m.Msg == 0x0216 && _inMoveSize && !_liveResize && _drag == null) // WM_MOVING
        {
            // A border drag shares WM_ENTERSIZEMOVE. Only a caption move may use a snapshot.
            _drag = DragSurface.CaptureClient(this);
            if (_drag != null)
            {
                SuspendLayout();
                Controls.Add(_drag);
                _drag.BringToFront();
                _drag.Update();
            }
        }
        else if (m.Msg == 0x02E0 && _drag != null && m.LParam != IntPtr.Zero)
        {
            // A move uses the last suggestion at the final pointer position.
            _dragDpi = m.WParam;
            int destination = m.WParam.ToInt32() & 0xffff;
            if (!_moveRescaled && WindowState == FormWindowState.Normal &&
                GetWindowRect(Handle, out _moveOrigin))
            {
                // Don't carry a frame too large to fit the destination work area.
                // Once Windows has resized it, stay on live sizing for this drag.
                var area = Screen.FromHandle(Handle).WorkingArea;
                if (Width < area.Width && Height < area.Height)
                {
                    _moveTarget = Marshal.PtrToStructure<FrameRect>(m.LParam);
                    m.Result = IntPtr.Zero;
                    return;
                }
            }
            _moveRescaled = true;
            MinimumSize = MinimumAtDpi(destination);
            var r = Marshal.PtrToStructure<FrameRect>(m.LParam);
            // During the native drag all child windows are covered. Skip the
            // compositor copy and paint only the opaque preview at the new DPI.
            if (!SetWindowPos(Handle,IntPtr.Zero,r.Left,r.Top,Math.Max(MinimumSize.Width,r.Right-r.Left),
                Math.Max(MinimumSize.Height,r.Bottom-r.Top),0x0004|0x0010|0x0008|0x0100))
                Bounds = Rectangle.FromLTRB(r.Left,r.Top,r.Right,r.Bottom);
            _drag?.Invalidate();
            m.Result = IntPtr.Zero;
            return;
        }
        else if (m.Msg == 0x0232 && _inMoveSize) // WM_EXITSIZEMOVE
        {
            EndLiveDpi();
            _inMoveSize = _liveResize = false;
            if (_drag != null) FinishMovePreview();
            else FinishLiveLayout();
        }

        if (HandleNightFrame(ref m)) return;
        if (m.Msg == DiskAtlas.Native.Win32.WM_HOTKEY &&
            m.WParam.ToInt32() == DiskAtlas.Infra.HotkeySpec.DefaultHotkeyId)
        {
            long now = Environment.TickCount64;
            if (now - _lastHotkeyTick >= 350)
            {
                _lastHotkeyTick = now;
                _shell.ShowCommandPanel();
            }

            return;
        }

        base.WndProc(ref m);
    }


    private void FinishLiveLayout()
    {
        if (_activePage is { } page) FinishVisibleCards(page);
    }

    private sealed class WorkspacePanel : Panel
    {
        private bool _moving;
        internal bool Buffering => _moving;

        internal void BufferGesture(bool active)
        {
            if (_moving == active) return;
            _moving = active;
            if (IsHandleCreated) UpdateStyles();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                const int composited = 0x02000000;
                var cp = base.CreateParams;
                if (_moving) cp.ExStyle |= composited;
                return cp;
            }
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool RedrawWindow(nint handle, nint bounds, nint region, uint flags);

    internal void BufferNavigation(bool active) => _workspace.BufferGesture(active);

    internal void ResizeNavigation(int width)
    {
        if (!_workspace.IsHandleCreated || !_workspace.Visible) { _sidebar.Width = width; return; }
        var hwnd = _workspace.Handle;
        var pinned = _activePage?.Controls.Find("DetailsResizeGrip", true)
            .FirstOrDefault(c => c.Visible)?.Parent;
        Rectangle PreviewBounds() => pinned?.Visible == true ?
            _workspace.RectangleToClient(pinned.RectangleToScreen(pinned.ClientRectangle)) : Rectangle.Empty;

        var preview = PreviewBounds();
        const int setRedraw = 0xb;
        Native.Win32.SendMessage(hwnd, setRedraw, 0, 0);
        try
        {
            _sidebar.Width = width;
            FinishLiveLayout();
        }
        finally { Native.Win32.SendMessage(hwnd, setRedraw, 1, 0); }

        const uint invalidate = 1, noErase = 0x20, children = 0x80, now = 0x100, frame = 0x400;
        const uint flush = invalidate | noErase | children | now | frame;
        // The pinned preview needs no repaint if it stayed in the same screen pixels.
        if (!preview.IsEmpty && preview == PreviewBounds())
        {
            using var area = new Region(_workspace.ClientRectangle);
            area.Exclude(preview);
            nint dirty;
            using (var g = _workspace.CreateGraphics()) dirty = area.GetHrgn(g);
            try
            {
                if (RedrawWindow(hwnd, 0, dirty, flush)) return;
            }
            finally { area.ReleaseHrgn(dirty); }
        }
        if (!RedrawWindow(hwnd, 0, 0, flush)) _workspace.Invalidate(true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintInfo
    {
        public nint Hdc;
        public int Erase;
        public FrameRect Clip;
        public int Restore, Update;
        public FrameRect Reserved1, Reserved2;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint BeginPaint(nint window, out PaintInfo info);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EndPaint(nint window, ref PaintInfo info);

    private static bool PaintSearchHint(nint window)
    {
        if (Control.FromHandle(window) is not NativeSearchEdit { Focused: false,
            TextLength: 0, Composing: false, RightToLeft: RightToLeft.No,
            TextAlign: HorizontalAlignment.Left, PlaceholderText.Length: > 0 } edit) return false;
        // An empty native edit normally invalidates itself a second time to paint its hint.
        nint hdc = BeginPaint(window, out var info);
        if (hdc == 0) return false;
        try
        {
            using var g = Graphics.FromHdc(hdc);
            g.Clear(edit.BackColor);
            var bounds = edit.ClientRectangle;
            bounds.Offset(1, 1);
            TextRenderer.DrawText(g, edit.PlaceholderText, edit.Font, bounds, SystemColors.GrayText,
                TextFormatFlags.Top | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }
        finally { EndPaint(window, ref info); }
        return true;
    }

    private void BeginFrame() => _frameDepth++;

    private void EndFrame()
    {
        if (--_frameDepth != 0 || _liveDpi) return;
        const uint children = 0x80, now = 0x100;
        if (!_liveResize || !RedrawWindow(Handle, 0, 0, children | now)) Invalidate(true);
    }

    private void EndLiveDpi()
    {
        if (!_liveDpi) return;
        _liveDpi = false;
        if (IsDisposed) return;
        BeginFrame();
        try { ResumeLayout(true); }
        finally
        {
            try { ResumeAtFinalSize(_host); }
            finally { EndFrame(); }
        }
    }

    private void FinishMovePreview()
    {
        if (_drag is not { } surface) return;
        _drag = null;
        bool resumeForm = true;
        try
        {
            if (_dragDpi != IntPtr.Zero && (_dragDpi.ToInt32() & 0xffff) != DeviceDpi)
            {
                // Coalesce child layout until both WinForms and the theme use
                // the final DPI. Inactive pages are remeasured when shown.
                Ui.SuspendLayoutRecursive(_host);
                try
                {
                    var dpiValue = (IntPtr)(_dragDpi.ToInt32() & 0xffff);
                    NotifyDpi(_beforeDpi, 0x02E2, dpiValue);
                    var rect = DragEndBounds(dpiValue.ToInt32());
                    var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<FrameRect>());
                    try
                    {
                        Marshal.StructureToPtr(rect, ptr, false);
                        var dpi = Message.Create(Handle, 0x02E0, _dragDpi, ptr);
                        base.WndProc(ref dpi);
                        MinimumSize = MinimumAtDpi(DeviceDpi);
                    }
                    finally { Marshal.FreeHGlobal(ptr); }
                    NotifyDpi(_afterDpi, 0x02E3, dpiValue);
                    // Keep the preview in place until the final metrics are ready.
                    _dpiPending = false;
                    ApplyThemeAfterDpiChange();
                }
                finally
                {
                    // Lay out the final frame first. A child-first resume would measure at the
                    // old host width, then repeat the entire pass when the form docks it.
                    resumeForm = false;
                    try { ResumeLayout(true); }
                    finally { ResumeAtFinalSize(_host); }
                }
            }
        }
        finally
        {
            _beforeDpi.Clear();
            _afterDpi.Clear();
            _dragDpi = IntPtr.Zero;
            _moveTarget = _moveOrigin = default;
            _moveRescaled = false;
            try
            {
                if (resumeForm) ResumeLayout(true);
                if (_activePage is { } page) FinishVisibleCards(page);
            }
            finally { surface.Dispose(); }
            Invalidate(true);
        }
    }

    // Restore only missing corner clips before presenting the changed bounds.
    private static void FinishVisibleCards(Control root)
    {
        if (!root.Visible) return;
        if (root is CardPanel { IsHandleCreated: true, Region: null } card) card.RefreshRegion();
        foreach (Control child in root.Controls) FinishVisibleCards(child);
    }

    private static void ResumeAtFinalSize(Control root)
    {
        root.ResumeLayout(true);
        foreach (Control child in root.Controls) ResumeAtFinalSize(child);
    }

    protected override void OnLoad(EventArgs e)
    {
        // Restore geometry before the first show to avoid a center-then-jump flash.
        ApplySavedWindowGeometry();
        base.OnLoad(e);
    }

    /// <summary>Restores saved bounds; requires a 120x80 overlap with some screen's work area, else centers at 78%.</summary>
    private void ApplySavedWindowGeometry()
    {
        var cfg = _shell.Config;
        // Sizes are logical pixels with the DPI at save time; an old config (WindowDpi = 0) is read at the current DPI.
        double factor = cfg.WindowDpi > 0 ? DeviceDpi / (double)cfg.WindowDpi : 1d;
        int savedWidth = (int)Math.Round(cfg.WindowWidth * factor);
        int savedHeight = (int)Math.Round(cfg.WindowHeight * factor);
        if (savedWidth >= MinimumSize.Width && savedHeight >= MinimumSize.Height)
        {
            var saved = new Rectangle(cfg.WindowX, cfg.WindowY, savedWidth, savedHeight);
            Screen? screen = Screen.AllScreens
                .Select(s => new { Screen = s, Visible = IntersectionArea(s.WorkingArea, saved) })
                .Where(pair => pair.Visible >= 120 * 80)
                .OrderByDescending(pair => pair.Visible)
                .Select(pair => pair.Screen)
                .FirstOrDefault();

            if (screen is not null)
            {
                var work = screen.WorkingArea;
                int width = Math.Min(saved.Width, Math.Max(MinimumSize.Width, work.Width));
                int height = Math.Min(saved.Height, Math.Max(MinimumSize.Height, work.Height));
                int x = Math.Clamp(saved.X, work.Left, Math.Max(work.Left, work.Right - width));
                int y = Math.Clamp(saved.Y, work.Top, Math.Max(work.Top, work.Bottom - height));
                StartPosition = FormStartPosition.Manual;
                Bounds = new Rectangle(x, y, width, height);
            }
        }

        if (cfg.WindowMaximized)
        {
            WindowState = FormWindowState.Maximized;
        }
    }

    private static int IntersectionArea(Rectangle a, Rectangle b)
    {
        var overlap = Rectangle.Intersect(a, b);
        return overlap.IsEmpty ? 0 : overlap.Width * overlap.Height;
    }

    /// <summary>Writes geometry to memory only; AppShell persists on exit. Maximized saves RestoreBounds plus a flag.</summary>
    private void PersistWindowGeometry()
    {
        if (IsDisposed || WindowState == FormWindowState.Minimized)
        {
            return;
        }

        Rectangle bounds = WindowState == FormWindowState.Maximized ? RestoreBounds : Bounds;
        if (bounds.Width < MinimumSize.Width || bounds.Height < MinimumSize.Height)
        {
            return;
        }

        var cfg = _shell.Config;
        int dpi = DeviceDpi > 0 ? DeviceDpi : 96;
        cfg.WindowX = bounds.X;
        cfg.WindowY = bounds.Y;
        cfg.WindowWidth = (int)Math.Round(bounds.Width * 96d / dpi);
        cfg.WindowHeight = (int)Math.Round(bounds.Height * 96d / dpi);
        cfg.WindowDpi = dpi;
        cfg.WindowMaximized = WindowState == FormWindowState.Maximized;
    }
}

/// <summary>Runtime fallback for the app icon when the embedded resource is missing (single-file publish).</summary>
internal static class AppLogo
{
    public static Icon Create()
    {
        using var bitmap = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.Clear(Color.Transparent);

            var tile = new Rectangle(4, 4, 56, 56);
            using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                       tile, Color.FromArgb(42, 68, 122), Color.FromArgb(16, 26, 50),
                       System.Drawing.Drawing2D.LinearGradientMode.Vertical))
            {
                Theme.FillRoundedRectangle(g, brush, tile, 13);
            }

            using (var rim = new Pen(Color.FromArgb(98, 132, 198), 1f))
            {
                Theme.DrawRoundedRectangle(g, rim, tile, 13);
            }

            const float cx = 32f, cy = 32f, outer = 21.5f, inner = 13.75f;
            using (var pen = new Pen(Color.FromArgb(170, 91, 141, 239), 2.25f))
            {
                g.DrawEllipse(pen, cx - outer, cy - outer, outer * 2, outer * 2);
            }

            using (var pen = new Pen(Color.FromArgb(110, 91, 141, 239), 1.75f))
            {
                g.DrawEllipse(pen, cx - inner, cy - inner, inner * 2, inner * 2);
            }

            const float a0 = -84f, a1 = -18f;
            const int steps = 56;
            float span = (a1 - a0) / steps;
            for (int i = 0; i < steps; i++)
            {
                float u = i / (steps - 1f);
                using var sweep = new SolidBrush(Color.FromArgb((int)(70 + 185 * MathF.Pow(u, 1.3f)), 124, 166, 246));
                g.FillPie(sweep, cx - outer + 1.5f, cy - outer + 1.5f, (outer - 1.5f) * 2, (outer - 1.5f) * 2,
                    a0 + (a1 - a0) * u, span + 1.2f);
            }

            float edge = a1 * MathF.PI / 180f;
            using (var pen = new Pen(Color.FromArgb(232, 238, 249), 2.25f)
                   {
                       StartCap = System.Drawing.Drawing2D.LineCap.Round,
                       EndCap = System.Drawing.Drawing2D.LineCap.Round,
                   })
            {
                g.DrawLine(pen, cx, cy, cx + outer * MathF.Cos(edge), cy + outer * MathF.Sin(edge));
            }

            using (var pivot = new SolidBrush(Color.FromArgb(232, 238, 249)))
            {
                g.FillEllipse(pivot, cx - 3.25f, cy - 3.25f, 6.5f, 6.5f);
            }

            float blip = -58f * MathF.PI / 180f;
            using (var mark = new SolidBrush(Color.FromArgb(240, 180, 91)))
            {
                g.FillEllipse(mark, cx + 15.5f * MathF.Cos(blip) - 3.25f, cy + 15.5f * MathF.Sin(blip) - 3.25f, 6.5f, 6.5f);
            }
        }

        // Icon.FromHandle does not own the handle; copy the bitmap and destroy the temporary HICON or each call leaks one.
        var handle = bitmap.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(handle);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}

using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using DiskAtlas.Core;
using DiskAtlas.Core.Content;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

/// <summary>
/// Square detail button mounted at the far right of FullTextPage's tabs/speed bar.
/// 1:1 visual match with indexing-details-popup-proposal.html (.detail-square-btn).
/// </summary>
internal sealed class IndexingDetailButton : Button
{
    private bool _hover, _down, _popupOpen, _liveRunning;
    private float _pulsePhase;

    internal bool PopupOpen
    {
        get => _popupOpen;
        set { if (_popupOpen != value) { _popupOpen = value; Invalidate(); } }
    }

    internal bool LiveRunning
    {
        get => _liveRunning;
        set { if (_liveRunning != value) { _liveRunning = value; Invalidate(); } }
    }

    internal void StepPulse(float delta)
    {
        if (!_liveRunning) return;
        _pulsePhase = (_pulsePhase + delta) % (MathF.PI * 2f);
        Invalidate();
    }

    internal IndexingDetailButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        TabStop = true;
        UseMnemonic = false;
        Name = "IndexingDetailSquareBtn";
        Text = L10n.T("索引实时详情", "Indexing details");
        AccessibleName = Text;
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = _down = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { _down = true; Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _down = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var t = Theme.Current;
        int D(int n) => Math.Max(1, (int)Math.Round(n * Math.Max(96, DeviceDpi) / 96d));
        float sc = Math.Max(96, DeviceDpi) / 96f;

        g.Clear(Parent?.BackColor ?? t.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        var rect = new Rectangle(0, 0, Math.Max(4, Width - 1), Math.Max(4, Height - 1));
        int rad = D(7);
        var fill = _popupOpen ? t.PrimarySubtle
            : _down ? t.PrimarySubtle
            : _hover ? t.SurfaceHover
            : t.Surface;
        var border = _popupOpen ? t.Primary
            : Focused && ShowFocusCues ? t.BorderFocus
            : _hover ? t.BorderStrong
            : t.Border;
        var ink = _popupOpen ? t.Primary : _hover ? t.TextPrimary : t.TextSecondary;

        using (var path = Theme.CreateRoundedPath(rect, rad))
        using (var bg = new SolidBrush(fill))
        using (var pen = new Pen(border, 1f))
        {
            g.FillPath(bg, path);
            g.DrawPath(pen, path);
        }

        // Exact 14x14 detail-list vector icon matching HTML SVG
        var state = g.Save();
        float iconSize = 14f * sc;
        g.TranslateTransform((Width - iconSize) / 2f, (Height - iconSize) / 2f);
        g.ScaleTransform(iconSize / 16f, iconSize / 16f);
        using (var pen = new Pen(ink, 1.45f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        using (var dotBrush = new SolidBrush(ink))
        {
            g.DrawLine(pen, 5.5f, 4f, 13.5f, 4f);
            g.DrawLine(pen, 5.5f, 8f, 13.5f, 8f);
            g.DrawLine(pen, 5.5f, 12f, 11.5f, 12f);
            g.FillEllipse(dotBrush, 1.6f, 3.1f, 1.8f, 1.8f);
            g.FillEllipse(dotBrush, 1.6f, 7.1f, 1.8f, 1.8f);
            g.FillEllipse(dotBrush, 1.6f, 11.1f, 1.8f, 1.8f);
        }
        g.Restore(state);

        // Live pulsing indicator dot at top-right when indexing is active
        if (_liveRunning)
        {
            float pulse = 0.55f + 0.45f * MathF.Sin(_pulsePhase);
            int dot = D(5);
            int ring = D(2);
            int dx = Width - D(3) - dot;
            int dy = D(3);
            using (var halo = new SolidBrush(fill))
                g.FillEllipse(halo, dx - ring, dy - ring, dot + ring * 2, dot + ring * 2);
            using (var db = new SolidBrush(Color.FromArgb((int)(255 * pulse), t.Primary)))
                g.FillEllipse(db, dx, dy, dot, dot);
        }
    }
}

/// <summary>
/// Modeless real-time indexing details floating popup.
/// Implemented 1:1 to docs/indexing-details-popup-proposal.html with exact Theme.cs tokens,
/// zero-flicker virtualized list rendering, animated tab underline, pure graphic spinner marker,
/// tail-append Done list, tail-pop Pending list, Pin/Min/Max/Close titlebar, and context menu.
/// </summary>
internal sealed class IndexingDetailsPopup : Form
{
    private const int TabActive = 0;
    private const int TabDone = 1;
    private const int TabPending = 2;

    private readonly AppShell _shell;
    private readonly Action<string>? _onNotice;
    private readonly Action<bool>? _onVisibilityChanged;

    private readonly TitleBarControl _titleBar;
    private readonly MetricsStripControl _metrics;
    private readonly TabsToolbarControl _tabsBar;
    private readonly VirtualFileListControl _list;
    private readonly FooterBarControl _footer;
    private readonly ContextMenuStrip _ctxMenu;
    private readonly ToolStripMenuItem _ctxOpen;
    private readonly ToolStripMenuItem _ctxPriority;
    private readonly ToolStripMenuItem _ctxRetry;
    private readonly ThemedToolTip _tips = new();

    private readonly System.Windows.Forms.Timer _pollTimer = new() { Interval = 220 };
    private readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 16 };
    private readonly System.Windows.Forms.Timer _tabAnimTimer = new() { Interval = 7 };
    private bool _highResTimerActive;

    private bool _pinned = true;
    private bool _collapsed;
    private bool _maximized;
    private Rectangle _restoreBounds;
    private int _restoreHeight;
    private int _currentTab = TabActive;
    private string _filterText = string.Empty;
    private bool _ocrOnly;
    private bool _placedOnce;
    private bool _allowRealClose;

    private long _lastActiveVer = -1, _lastDoneVer = -1, _lastDoneOcrVer = -1, _lastPendingVer = -1;
    private long _lastInvalidCount = -1;
    private long _doneTotalCount;
    private bool _doneHasMore, _doneOcrHasMore, _loadingMore;
    private List<IndexingDetailItem> _activeItems = [];
    private List<IndexingDetailItem> _doneItems = [];
    private List<IndexingDetailItem> _doneOcrItems = [];
    private List<IndexingDetailItem> _pendingItems = [];
    private IndexingDetailItem? _selected;
    private IndexingDetailItem? _ctxItem;

    private readonly Dictionary<(string Family, float Size, FontStyle Style), Font> _fontCache = [];
    private Font _fTitle = null!, _fBody = null!, _fBodySemi = null!, _fSmall = null!,
        _fSmallBold = null!, _fMicro = null!, _fMicroBold = null!, _fMono = null!, _fMonoBold = null!, _fMonoSmall = null!;

    private Font GetFont(string family, float size, FontStyle style)
    {
        var key = (family, size, style);
        if (!_fontCache.TryGetValue(key, out var font))
        {
            font = Theme.CreateFont(family, size, style);
            _fontCache[key] = font;
        }
        return font;
    }

    private int D(int px) => Math.Max(1, (int)Math.Round(px * Math.Max(96, DeviceDpi) / 96d));

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    private void BeginHighResTimer()
    {
        if (_highResTimerActive) return;
        try { _highResTimerActive = timeBeginPeriod(1) == 0; } catch { }
    }

    private void EndHighResTimer()
    {
        if (!_highResTimerActive) return;
        _highResTimerActive = false;
        try { timeEndPeriod(1); } catch { }
    }

    internal IndexingDetailsPopup(AppShell shell, Action<string>? onNotice, Action<bool>? onVisibilityChanged)
    {
        _shell = shell;
        _onNotice = onNotice;
        _onVisibilityChanged = onVisibilityChanged;

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.Sizable;
        ControlBox = false;
        Text = L10n.T("索引实时详情", "Indexing details");
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        KeyPreview = true;
        TopMost = _pinned;

        _titleBar = new TitleBarControl(this);
        _metrics = new MetricsStripControl(this);
        _tabsBar = new TabsToolbarControl(this);
        _list = new VirtualFileListControl(this);
        _footer = new FooterBarControl(this);

        Controls.AddRange([_titleBar, _metrics, _tabsBar, _list, _footer]);
        _ctxMenu = BuildContextMenu(out _ctxOpen, out _ctxPriority, out _ctxRetry);

        Size = new Size(D(700), D(472));
        MinimumSize = new Size(D(640), D(370));
        _restoreHeight = Height;

        _titleBar.PinClicked += TogglePin;
        _titleBar.MinClicked += ToggleCollapsed;
        _titleBar.MaxClicked += ToggleMaximized;
        _titleBar.CloseClicked += HidePopup;
        _titleBar.DragRequested += BeginWindowDrag;
        _titleBar.DoubleClickTitle += () => { if (_collapsed) ToggleCollapsed(); else ToggleMaximized(); };

        _metrics.JumpTab += SwitchTab;
        _tabsBar.TabSelected += SwitchTab;
        _tabsBar.FilterChanged += text => { _filterText = text; RebuildFilteredList(resetScroll: false); };
        _tabsBar.OcrOnlyToggled += only =>
        {
            _ocrOnly = only;
            if (_ocrOnly && _currentTab == TabDone && _doneOcrItems.Count == 0 && _doneOcrHasMore)
                RequestLoadMore(500);
            RebuildFilteredList(resetScroll: true);
        };

        _list.SelectionChanged += OnSelectionChanged;
        _list.ItemActivated += OpenItem;
        _list.ItemContextRequested += ShowItemContextMenu;
        _list.LoadMoreRequested += RequestLoadMore;

        _footer.OpenFileClicked += () => { if (_selected != null) OpenItem(_selected); };
        _footer.OpenDirClicked += () => { if (_selected != null) LocateItem(_selected); };
        _footer.ExportClicked += ExportCurrentList;

        _pollTimer.Tick += (_, _) => PollTelemetry();
        _animTimer.Tick += (_, _) => StepAnimations();
        _tabAnimTimer.Tick += (_, _) => StepTabIndicator();

        ApplyTheme();
    }

    internal void ToggleNear(Control anchor)
    {
        if (Visible && !_collapsed)
        {
            HidePopup();
            return;
        }
        ShowNear(anchor);
    }

    internal void ShowNear(Control anchor)
    {
        if (IsDisposed) return;
        if (!_placedOnce)
        {
            _placedOnce = true;
            var screen = Screen.FromControl(anchor).WorkingArea;
            var pt = anchor.PointToScreen(new Point(anchor.Width, anchor.Height));
            int x = Math.Clamp(pt.X - Width, screen.Left + D(12), Math.Max(screen.Left + D(12), screen.Right - Width - D(16)));
            int y = Math.Clamp(pt.Y + D(10), screen.Top + D(12), Math.Max(screen.Top + D(12), screen.Bottom - Height - D(16)));
            Location = new Point(x, y);
        }
        if (_collapsed) ToggleCollapsed();
        ApplyTheme();
        _ = Task.Run(() => _shell.Service.Content.Details.EnsureSeeded(_shell.Service.Content, _shell.Service.Engine));
        PollTelemetry(force: true);
        if (!Visible) Show();
        else BringToFront();
        TopMost = _pinned;
        _pollTimer.Start();
        _animTimer.Start();
        _onVisibilityChanged?.Invoke(true);
    }

    internal void HidePopup()
    {
        if (IsDisposed) return;
        _pollTimer.Stop();
        _animTimer.Stop();
        _tabAnimTimer.Stop();
        EndHighResTimer();
        Hide();
        _onVisibilityChanged?.Invoke(false);
    }

    internal void ClosePermanently()
    {
        _allowRealClose = true;
        _pollTimer.Stop();
        _animTimer.Stop();
        _tabAnimTimer.Stop();
        EndHighResTimer();
        if (!IsDisposed) Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowRealClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HidePopup();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyWindowFrameAttributes();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        MinimumSize = _collapsed ? new Size(D(360), D(42)) : new Size(D(640), D(370));
        ApplyTheme();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            if (_ctxMenu.Visible) _ctxMenu.Close();
            else HidePopup();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_NCCALCSIZE = 0x0083;
        const int WM_NCHITTEST = 0x0084;
        const int WM_GETMINMAXINFO = 0x0024;
        if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
        {
            m.Result = IntPtr.Zero;
            return;
        }
        if (m.Msg == WM_GETMINMAXINFO && m.LParam != IntPtr.Zero)
        {
            base.WndProc(ref m);
            return;
        }
        if (m.Msg == WM_NCHITTEST && !_maximized)
        {
            int x = (short)((long)m.LParam & 0xFFFF);
            int y = (short)(((long)m.LParam >> 16) & 0xFFFF);
            var pt = PointToClient(new Point(x, y));
            int grip = D(6);
            int corner = D(14);
            if (!_collapsed)
            {
                if (pt.X >= Width - corner && pt.Y >= Height - corner) { m.Result = (IntPtr)17; return; } // HTBOTTOMRIGHT
                if (pt.X <= corner && pt.Y >= Height - corner) { m.Result = (IntPtr)16; return; }         // HTBOTTOMLEFT
                if (pt.X >= Width - corner && pt.Y <= corner) { m.Result = (IntPtr)14; return; }          // HTTOPRIGHT
                if (pt.X <= corner && pt.Y <= corner) { m.Result = (IntPtr)13; return; }                  // HTTOPLEFT
                if (pt.X <= grip) { m.Result = (IntPtr)10; return; }                                      // HTLEFT
                if (pt.X >= Width - grip) { m.Result = (IntPtr)11; return; }                              // HTRIGHT
                if (pt.Y <= grip) { m.Result = (IntPtr)12; return; }                                      // HTTOP
                if (pt.Y >= Height - grip) { m.Result = (IntPtr)15; return; }                             // HTBOTTOM
            }
            else
            {
                if (pt.X <= grip) { m.Result = (IntPtr)10; return; }
                if (pt.X >= Width - grip) { m.Result = (IntPtr)11; return; }
            }
        }
        base.WndProc(ref m);
    }

    private void BeginWindowDrag()
    {
        if (_maximized) return;
        ReleaseCapture();
        SendMessage(Handle, 0x00A1, (IntPtr)2, IntPtr.Zero); // WM_NCLBUTTONDOWN HTCAPTION
    }

    private void TogglePin()
    {
        _pinned = !_pinned;
        TopMost = _pinned;
        _titleBar.Pinned = _pinned;
        ApplyWindowFrameAttributes();
        Invalidate();
    }

    private void ToggleCollapsed()
    {
        if (_maximized) ToggleMaximized();
        _collapsed = !_collapsed;
        if (_collapsed)
        {
            _restoreHeight = Height;
            MinimumSize = new Size(D(360), D(42));
            Height = D(42);
        }
        else
        {
            MinimumSize = new Size(D(640), D(370));
            Height = Math.Max(D(370), _restoreHeight);
        }
        _metrics.Visible = _tabsBar.Visible = _list.Visible = _footer.Visible = !_collapsed;
        _titleBar.Collapsed = _collapsed;
        LayoutChildren();
        Invalidate();
    }

    private void ToggleMaximized()
    {
        if (_collapsed) ToggleCollapsed();
        if (!_maximized)
        {
            _restoreBounds = Bounds;
            var work = Screen.FromControl(this).WorkingArea;
            int pad = D(16);
            Bounds = new Rectangle(work.Left + pad, work.Top + pad,
                Math.Max(D(640), work.Width - pad * 2), Math.Max(D(370), work.Height - pad * 2));
            _maximized = true;
        }
        else
        {
            Bounds = _restoreBounds.Width > 0 ? _restoreBounds : new Rectangle(Location, new Size(D(700), D(472)));
            _maximized = false;
        }
        _titleBar.Maximized = _maximized;
        LayoutChildren();
        Invalidate();
    }

    internal void ApplyTheme()
    {
        var t = Theme.Current;
        string family = t.FontBody.Name;
        _fTitle = GetFont(family, 9.75f, FontStyle.Bold);
        _fBody = GetFont(family, 9.25f, FontStyle.Regular);
        _fBodySemi = GetFont(family, 9.25f, FontStyle.Bold);
        _fSmall = GetFont(family, 8.6f, FontStyle.Regular);
        _fSmallBold = GetFont(family, 8.6f, FontStyle.Bold);
        _fMicro = GetFont(family, 8.1f, FontStyle.Regular);
        _fMicroBold = GetFont(family, 7.6f, FontStyle.Bold);
        _fMono = GetFont("Consolas", 8.8f, FontStyle.Regular);
        _fMonoBold = GetFont("Consolas", 9.75f, FontStyle.Bold);
        _fMonoSmall = GetFont("Consolas", 8.25f, FontStyle.Regular);

        BackColor = t.Background;
        ForeColor = t.TextPrimary;
        Font = _fBody;

        _titleBar.ApplyTheme();
        _metrics.ApplyTheme();
        _tabsBar.ApplyTheme();
        _list.ApplyTheme();
        _footer.ApplyTheme();
        if (_ctxMenu.IsHandleCreated) PopupChrome.Refresh(_ctxMenu);
        _ctxOpen.Font = _fBodySemi;
        ApplyWindowFrameAttributes();
        LayoutChildren();
        _titleBar.PerformLayout();
        _tabsBar.PerformLayout();
        _footer.PerformLayout();
        Invalidate(true);
    }

    private void ApplyWindowFrameAttributes()
    {
        if (!IsHandleCreated) return;
        var t = Theme.Current;
        t.ApplyFormWindowAttributes(this);
        try
        {
            int border = _pinned ? (t.Primary.R | (t.Primary.G << 8) | (t.Primary.B << 16))
                                 : (t.BorderStrong.R | (t.BorderStrong.G << 8) | (t.BorderStrong.B << 16));
            DwmSetWindowAttribute(Handle, 34, ref border, sizeof(int)); // DWMWA_BORDER_COLOR
        }
        catch { }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutChildren();
        Invalidate();
    }

    private void LayoutChildren()
    {
        if (IsDisposed || _titleBar == null || _metrics == null || _tabsBar == null || _list == null || _footer == null || Width < 60 || Height < 30) return;
        int b = 1; // 1px frame border
        int innerW = Math.Max(1, Width - b * 2);
        int titleH = D(42);
        _titleBar.SetBounds(b, b, innerW, Math.Min(titleH, Math.Max(1, Height - b * 2)));
        if (_collapsed) return;

        int padX = D(12);
        int padTop = D(10);
        int gap = D(9);
        int footH = D(36);
        int metricsH = D(38);
        int tabsH = D(33);

        int y = _titleBar.Bottom + padTop;
        int bodyW = Math.Max(1, innerW - padX * 2);
        _metrics.SetBounds(b + padX, y, bodyW, metricsH);
        y = _metrics.Bottom + gap;
        _tabsBar.SetBounds(b + padX, y, bodyW, tabsH);
        y = _tabsBar.Bottom + gap;
        int listH = Math.Max(D(80), Height - b - footH - y);
        _list.SetBounds(b + padX, y, bodyW, listH);
        _footer.SetBounds(b, Height - b - footH, innerW, footH);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var t = Theme.Current;
        var g = e.Graphics;
        // Crisp 1px window border (Primary blue highlight when Pinned, BorderStrong when Unpinned)
        using var pen = new Pen(_pinned ? t.Primary : t.BorderStrong, 1f);
        g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

        // Subtle bottom-right resize grip matching HTML (.resize-handle)
        if (!_collapsed && !_maximized)
        {
            g.SmoothingMode = SmoothingMode.None;
            int m = D(4), len = D(7);
            using var gp = new Pen(Color.FromArgb(115, t.TextMuted), Math.Max(1f, D(1) * 1.5f));
            g.DrawLine(gp, Width - m - len, Height - m, Width - m, Height - m);
            g.DrawLine(gp, Width - m, Height - m - len, Width - m, Height - m);
        }
    }

    private void SwitchTab(int tab)
    {
        if (tab == _currentTab) return;
        _currentTab = tab;
        _tabsBar.SelectedTab = tab;
        StartTabSlideAnimation();
        if (_currentTab == TabDone && _ocrOnly && _doneOcrItems.Count == 0 && _doneOcrHasMore)
            RequestLoadMore(500);
        RebuildFilteredList(resetScroll: true);
    }

    private void StartTabSlideAnimation()
    {
        EnsureHighFpsMotionRunning();
        _tabsBar.StepIndicator(forcePaint: true);
    }

    private void EnsureHighFpsMotionRunning()
    {
        if (!_tabsBar.IsIndicatorAnimating && !_list.HasActiveMotion) return;
        BeginHighResTimer();
        if (!_tabAnimTimer.Enabled) _tabAnimTimer.Start();
    }

    private void StepTabIndicator()
    {
        if (IsDisposed || !Visible)
        {
            _tabAnimTimer.Stop();
            EndHighResTimer();
            return;
        }
        bool tabMoving = _tabsBar.StepIndicator(forcePaint: true);
        bool listMoving = _currentTab == TabActive && _list.StepVanishMotion(forcePaint: true);
        if (!tabMoving && !listMoving)
        {
            _tabAnimTimer.Stop();
            EndHighResTimer();
        }
    }

    private void RequestLoadMore(int batchSize)
    {
        if (_loadingMore || IsDisposed) return;
        bool ocrMode = _ocrOnly;
        _loadingMore = true;
        _list.SetLoadMoreState(CanShowLoadMore(), ocrMode ? _doneOcrItems.Count : _doneItems.Count, _doneTotalCount, ocrMode, loading: true);
        _ = Task.Run(() =>
        {
            int added = _shell.Service.Content.Details.LoadMoreDone(_shell.Service.Content, _shell.Service.Engine, batchSize, ocrMode);
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke((Action)(() =>
                {
                    _loadingMore = false;
                    if (IsDisposed) return;
                    PollTelemetry(force: true);
                    if (added > 0)
                        _footer.ShowTempHint(L10n.T($"已加载更多 {added:N0} 项", $"Loaded {added:N0} more items"));
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        });
    }

    private bool CanShowLoadMore() =>
        _currentTab == TabDone && (_ocrOnly ? _doneOcrHasMore : _doneHasMore);

    private void PollTelemetry(bool force = false)
    {
        if (IsDisposed || !Visible) return;
        var content = _shell.Service.Content;
        var snap = content.Details.Capture(content, _shell.Service,
            force ? -1 : _lastActiveVer,
            force ? -1 : _lastDoneVer,
            force ? -1 : _lastPendingVer,
            force ? -1 : _lastDoneOcrVer);

        bool activeChanged = snap.ActiveVersion != _lastActiveVer;
        bool doneChanged = snap.DoneVersion != _lastDoneVer;
        bool doneOcrChanged = snap.DoneOcrVersion != _lastDoneOcrVer;
        bool pendingChanged = snap.PendingVersion != _lastPendingVer;

        if (activeChanged) { _lastActiveVer = snap.ActiveVersion; _activeItems = snap.ActiveAndRecent; }
        if (doneChanged) { _lastDoneVer = snap.DoneVersion; _doneItems = snap.Done; }
        if (doneOcrChanged) { _lastDoneOcrVer = snap.DoneOcrVersion; _doneOcrItems = snap.DoneOcr; }
        if (pendingChanged) { _lastPendingVer = snap.PendingVersion; _pendingItems = snap.Pending; }

        _doneTotalCount = snap.DoneTotal;
        _doneHasMore = snap.DoneHasMore;
        _doneOcrHasMore = snap.DoneOcrHasMore;

        if (_lastInvalidCount != snap.InvalidCount)
        {
            _lastInvalidCount = snap.InvalidCount;
            _ = Task.Run(() => content.Details.EnsureSeeded(content, _shell.Service.Engine));
        }

        // Adaptive poll cadence: brisk 33 ms (~30 Hz) during active indexing so Tab 1 streams
        // and vanishes smoothly in lockstep with indexing speed; quiet 250 ms when idle.
        int targetPollMs = snap.IsRunning && !snap.IsPaused ? 33 : 250;
        if (_pollTimer.Interval != targetPollMs) _pollTimer.Interval = targetPollMs;

        _titleBar.UpdateLiveState(snap.IsRunning, snap.IsPaused, snap.PendingQueuedCount, snap.InvalidCount);
        _metrics.UpdateMetrics(snap.ActiveCount, snap.DoneTotal, snap.PendingTotal, snap.ItemsPerSecond, snap.IsRunning && !snap.IsPaused);
        _tabsBar.UpdateCounts(snap.ActiveCount, snap.DoneTotal, snap.PendingTotal);
        _footer.CheckTempExpiry();

        if ((_currentTab == TabActive && activeChanged) ||
            (_currentTab == TabDone && ((!_ocrOnly && doneChanged) || (_ocrOnly && doneOcrChanged))) ||
            (_currentTab == TabPending && pendingChanged) || force)
        {
            RebuildFilteredList(resetScroll: false);
        }
    }

    private void RebuildFilteredList(bool resetScroll)
    {
        var source = _currentTab switch
        {
            TabActive => _activeItems,
            TabDone => _ocrOnly ? _doneOcrItems : _doneItems,
            _ => _pendingItems,
        };
        string q = _filterText.Trim();
        List<IndexingDetailItem> filtered;
        if (q.Length == 0 && (!_ocrOnly || _currentTab == TabDone))
        {
            filtered = source;
        }
        else
        {
            filtered = new List<IndexingDetailItem>(source.Count);
            foreach (var item in source)
            {
                if (_ocrOnly && item.Ocr == IndexingOcrKind.None) continue;
                if (q.Length > 0 &&
                    !item.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !item.Dir.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !item.Ext.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !item.FailReason.Contains(q, StringComparison.OrdinalIgnoreCase))
                    continue;
                filtered.Add(item);
            }
        }
        bool showLoadMore = CanShowLoadMore();
        int loadedCount = _ocrOnly ? _doneOcrItems.Count : _doneItems.Count;
        _list.SetLoadMoreState(showLoadMore, loadedCount, _doneTotalCount, _ocrOnly, _loadingMore);
        // Preserve scroll offset strictly on Done (tail append / load more) and Pending (tail pop) so top rows NEVER jump!
        _list.SetItems(_currentTab, filtered, resetScroll);
        if (_currentTab == TabActive && _list.HasActiveMotion) EnsureHighFpsMotionRunning();
    }

    private void StepAnimations()
    {
        if (IsDisposed || !Visible) return;
        _titleBar.StepPulse();
        if (_currentTab == TabActive) _list.StepSpinner();
    }

    private void OnSelectionChanged(IndexingDetailItem? item)
    {
        _selected = item;
        _footer.SetSelected(item);
    }

    private void OpenItem(IndexingDetailItem item)
    {
        var res = FileOps.Open(item.FullPath);
        _footer.ShowTempHint(res.Success ? L10n.T($"已打开：{item.Name}", $"Opened: {item.Name}") : res.Message);
    }

    private void LocateItem(IndexingDetailItem item)
    {
        var res = FileOps.OpenLocation(item.FullPath);
        _footer.ShowTempHint(res.Success ? L10n.T($"已定位目录：{item.Dir}", $"Opened folder: {item.Dir}") : res.Message);
    }

    private void ShowItemContextMenu(IndexingDetailItem item, Point screenPt)
    {
        _ctxItem = item;
        _ctxPriority.Visible = _currentTab == TabPending && !item.IsFailed;
        _ctxRetry.Visible = _currentTab == TabPending && item.IsFailed;
        _ctxMenu.Show(screenPt);
    }

    private ContextMenuStrip BuildContextMenu(out ToolStripMenuItem openItem, out ToolStripMenuItem priorityItem, out ToolStripMenuItem retryItem)
    {
        var menu = ThemedMenus.Apply(new ContextMenuStrip());
        var open = openItem = new ToolStripMenuItem(L10n.T("打开文件", "Open file"))
        {
            ShortcutKeyDisplayString = L10n.T("双击", "Dbl-click"),
        };
        open.Click += (_, _) => { if (_ctxItem != null) OpenItem(_ctxItem); };

        var locate = new ToolStripMenuItem(L10n.T("打开所在目录", "Open folder"));
        locate.Click += (_, _) => { if (_ctxItem != null) LocateItem(_ctxItem); };

        var copyPath = new ToolStripMenuItem(L10n.T("复制完整路径", "Copy full path"));
        copyPath.Click += (_, _) =>
        {
            if (_ctxItem != null)
            {
                FileOps.CopyText(this, _ctxItem.FullPath);
                _footer.ShowTempHint(L10n.T("已复制完整路径", "Full path copied"));
            }
        };

        var copyName = new ToolStripMenuItem(L10n.T("复制文件名", "Copy file name"));
        copyName.Click += (_, _) =>
        {
            if (_ctxItem != null)
            {
                FileOps.CopyText(this, _ctxItem.Name);
                _footer.ShowTempHint(L10n.T("已复制文件名", "File name copied"));
            }
        };

        var copyDir = new ToolStripMenuItem(L10n.T("复制所在目录", "Copy folder"));
        copyDir.Click += (_, _) =>
        {
            if (_ctxItem != null)
            {
                FileOps.CopyText(this, _ctxItem.Dir);
                _footer.ShowTempHint(L10n.T("已复制所在目录", "Folder path copied"));
            }
        };

        priorityItem = new ToolStripMenuItem(L10n.T("优先识别此文件", "Prioritize this file"));
        priorityItem.Click += (_, _) =>
        {
            if (_ctxItem == null) return;
            _shell.Service.Content.PrioritizePendingFile(_ctxItem.FullPath);
            _footer.ShowTempHint(L10n.T($"已提升优先级：{_ctxItem.Name}", $"Prioritized: {_ctxItem.Name}"));
            _onNotice?.Invoke(L10n.T($"已将「{_ctxItem.Name}」设为优先识别", $"Prioritized \"{_ctxItem.Name}\""));
            PollTelemetry(force: true);
        };

        retryItem = new ToolStripMenuItem(L10n.T("重新加入待识别队列", "Re-queue for OCR retry"));
        retryItem.Click += (_, _) =>
        {
            if (_ctxItem == null) return;
            bool ok = _shell.Service.Content.RetryFailedFile(_ctxItem.DocId, _ctxItem.FullPath);
            _footer.ShowTempHint(ok
                ? L10n.T($"已重新加入待识别：{_ctxItem.Name}（点击更新文字索引开始）", $"Re-queued: {_ctxItem.Name}")
                : L10n.T("未能重新加入队列", "Failed to re-queue"));
            PollTelemetry(force: true);
        };

        var props = new ToolStripMenuItem(L10n.T("文件属性与识别详情", "File properties & OCR details"));
        props.Click += (_, _) =>
        {
            if (_ctxItem == null) return;
            string tabName = _currentTab switch
            {
                TabActive => _ctxItem.IsProcessing ? L10n.T("正在建立索引", "Indexing now") : L10n.T("本轮刚完成", "Recently finished"),
                TabDone => L10n.T("已建立索引", "Indexed"),
                _ => _ctxItem.IsFailed
                    ? L10n.T($"未能完整识别（{_ctxItem.FailReason}）", $"Unreadable ({_ctxItem.FailReason})")
                    : L10n.T("未建立索引（待识别）", "Pending"),
            };
            string detailLabel = _ctxItem.IsFailed ? L10n.T("未识别原因", "Failure reason") : L10n.T("OCR 策略", "OCR mode");
            string msg =
                L10n.T($"文件名：{_ctxItem.Name}\n所处位置：{_ctxItem.Dir}\n文件大小：{FormatBytes(_ctxItem.Size)} ({_ctxItem.Size:N0} 字节)\n格式类型：{_ctxItem.Ext}\n{detailLabel}：{_ctxItem.Note}\n当前状态：{tabName}",
                    $"Name: {_ctxItem.Name}\nFolder: {_ctxItem.Dir}\nSize: {FormatBytes(_ctxItem.Size)} ({_ctxItem.Size:N0} bytes)\nType: {_ctxItem.Ext}\n{detailLabel}: {_ctxItem.Note}\nStatus: {tabName}");
            MessageBox.Show(this, msg, L10n.T("文件属性与识别详情", "File details"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        };

        menu.Items.AddRange([open, locate, new ToolStripSeparator(), copyPath, copyName, copyDir, new ToolStripSeparator(), priorityItem, retryItem, props]);
        return menu;
    }

    private void ExportCurrentList()
    {
        var items = _list.CurrentItems;
        string tabSlug = _currentTab switch { TabActive => "indexing", TabDone => "indexed", _ => "pending" };
        using var dlg = new SaveFileDialog
        {
            Title = L10n.T("导出当前列表清单", "Export list"),
            Filter = "CSV (*.csv)|*.csv",
            FileName = $"diskatlas_{tabSlug}_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("名称,所处位置,完整路径,类型,大小(字节),OCR策略");
            static string Csv(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
            foreach (var it in items)
                sb.AppendLine($"{Csv(it.Name)},{Csv(it.Dir)},{Csv(it.FullPath)},{Csv(it.Ext)},{it.Size},{Csv(it.Note)}");
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            _footer.ShowTempHint(L10n.T($"已导出 {items.Count:N0} 条记录", $"Exported {items.Count:N0} rows"));
        }
        catch (Exception ex)
        {
            _footer.ShowTempHint(L10n.T("导出失败：", "Export failed: ") + ex.Message);
        }
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024 * 1024):0.##} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024d * 1024):0.#} MB";
        if (bytes >= 1024L) return $"{bytes / 1024d:0.#} KB";
        return $"{bytes} B";
    }

    internal static Color Blend(Color a, Color b, float t) => Color.FromArgb(
        (int)Math.Round(a.R + (b.R - a.R) * t),
        (int)Math.Round(a.G + (b.G - a.G) * t),
        (int)Math.Round(a.B + (b.B - a.B) * t));

    private void DisposeFonts()
    {
        foreach (var f in _fontCache.Values) f.Dispose();
        _fontCache.Clear();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pollTimer.Dispose();
            _animTimer.Dispose();
            _tabAnimTimer.Dispose();
            EndHighResTimer();
            _ctxMenu.Dispose();
            _tips.Dispose();
            DisposeFonts();
        }
        base.Dispose(disposing);
    }

    // Title bar with status pill, pin toggle, and window buttons.
    private sealed class TitleBarControl : Control
    {
        private readonly IndexingDetailsPopup _owner;
        private readonly CaptionIconButton _pin, _min, _max, _close;
        private bool _running, _paused;
        private long _pendingQueued, _invalidCount;
        private float _pulse;

        internal event Action? PinClicked, MinClicked, MaxClicked, CloseClicked, DragRequested, DoubleClickTitle;

        internal bool Pinned { set { _pin.Active = value; UpdatePinTip(value); } }
        internal bool Collapsed { set { _min.AltGlyph = value; _owner._tips.SetToolTip(_min, value ? L10n.T("展开窗口", "Expand") : L10n.T("最小化（折叠到标题栏）", "Collapse to title bar")); } }
        internal bool Maximized { set { _max.AltGlyph = value; _owner._tips.SetToolTip(_max, value ? L10n.T("还原", "Restore") : L10n.T("最大化", "Maximize")); } }

        internal TitleBarControl(IndexingDetailsPopup owner)
        {
            _owner = owner;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            _pin = new CaptionIconButton(CaptionKind.Pin) { Active = true, AccessibleName = L10n.T("固定在最前", "Pin on top") };
            _min = new CaptionIconButton(CaptionKind.Min) { AccessibleName = L10n.T("最小化", "Minimize") };
            _max = new CaptionIconButton(CaptionKind.Max) { AccessibleName = L10n.T("最大化", "Maximize") };
            _close = new CaptionIconButton(CaptionKind.Close) { AccessibleName = L10n.T("关闭", "Close") };
            _pin.Click += (_, _) => PinClicked?.Invoke();
            _min.Click += (_, _) => MinClicked?.Invoke();
            _max.Click += (_, _) => MaxClicked?.Invoke();
            _close.Click += (_, _) => CloseClicked?.Invoke();
            Controls.AddRange([_pin, _min, _max, _close]);
            UpdatePinTip(true);
            owner._tips.SetToolTip(_min, L10n.T("最小化（折叠到标题栏）", "Collapse to title bar"));
            owner._tips.SetToolTip(_max, L10n.T("最大化", "Maximize"));
            owner._tips.SetToolTip(_close, L10n.T("关闭", "Close"));
        }

        private void UpdatePinTip(bool pinned) =>
            _owner._tips.SetToolTip(_pin, pinned ? L10n.T("取消固定在最前", "Unpin") : L10n.T("固定在最前（置顶）", "Pin on top"));

        internal void ApplyTheme() { BackColor = Theme.Current.Surface; Invalidate(true); }

        internal void UpdateLiveState(bool running, bool paused, long pendingQueued, long invalidCount)
        {
            if (_running == running && _paused == paused && _pendingQueued == pendingQueued && _invalidCount == invalidCount) return;
            _running = running; _paused = paused; _pendingQueued = pendingQueued; _invalidCount = invalidCount;
            Invalidate();
        }

        internal void StepPulse()
        {
            if (!_running || _paused) return;
            _pulse = (_pulse + 0.09f) % (MathF.PI * 2f);
            Invalidate(new Rectangle(0, 0, Math.Max(1, _pin.Left), Height));
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int D(int n) => _owner.D(n);
            int bw = D(34), bh = D(32), gap = D(2);
            int y = (Height - 1 - bh) / 2;
            int x = Width - D(6);
            foreach (var b in new[] { _close, _max, _min, _pin })
            {
                x -= bw;
                b.SetBounds(x, y, bw, bh);
                x -= gap;
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && e.Clicks == 1) DragRequested?.Invoke();
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button == MouseButtons.Left) DoubleClickTitle?.Invoke();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (_owner._fTitle == null) return;
            var g = e.Graphics;
            var t = Theme.Current;
            int D(int n) => _owner.D(n);
            float sc = Math.Max(96, DeviceDpi) / 96f;

            g.Clear(t.Surface);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int lane = Height - 1;

            // Left icon box (18x18 rounded 5px)
            int x = D(13);
            int ico = D(18);
            var icoRect = new Rectangle(x, (lane - ico) / 2, ico, ico);
            using (var path = Theme.CreateRoundedPath(icoRect, D(5)))
            using (var fill = new SolidBrush(t.PrimarySubtle))
                g.FillPath(fill, path);

            var sv = g.Save();
            float s = 12f * sc;
            g.TranslateTransform(icoRect.X + (ico - s) / 2f, icoRect.Y + (ico - s) / 2f);
            g.ScaleTransform(s / 16f, s / 16f);
            using (var pen = new Pen(t.Primary, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var db = new SolidBrush(t.Primary))
            {
                g.DrawLine(pen, 5f, 4f, 13f, 4f);
                g.DrawLine(pen, 5f, 8f, 13f, 8f);
                g.DrawLine(pen, 5f, 12f, 10.5f, 12f);
                g.FillEllipse(db, 1.5f, 3f, 2f, 2f);
                g.FillEllipse(db, 1.5f, 7f, 2f, 2f);
                g.FillEllipse(db, 1.5f, 11f, 2f, 2f);
            }
            g.Restore(sv);
            x += ico + D(8);

            // Title text
            string title = L10n.T("索引实时详情", "Indexing details");
            const TextFormatFlags tf = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            int tw = TextRenderer.MeasureText(g, title, _owner._fTitle, new Size(int.MaxValue, lane), tf).Width;
            TextRenderer.DrawText(g, title, _owner._fTitle, new Rectangle(x, 0, tw + D(2), lane), t.TextPrimary, tf);
            x += tw + D(9);

            // Live pill badge
            bool active = _running && !_paused;
            bool warnOnly = !active && _pendingQueued == 0 && _invalidCount > 0;
            string badgeText = active ? L10n.T("实时更新", "Live")
                : _pendingQueued > 0 ? L10n.T("待更新", "Pending")
                : _invalidCount > 0 ? L10n.T($"{_invalidCount:N0} 项无法解码", $"{_invalidCount:N0} unreadable")
                : L10n.T("已完成", "Done");
            int bw = TextRenderer.MeasureText(g, badgeText, _owner._fMicroBold, new Size(int.MaxValue, lane), tf).Width;
            int pillH = D(20);
            int pillW = D(8) + D(6) + D(5) + bw + D(8);
            if (x + pillW + D(8) < _pin.Left)
            {
                var pillRect = new Rectangle(x, (lane - pillH) / 2, pillW, pillH);
                var pillBg = active ? t.PrimarySubtle : warnOnly ? t.WarningSubtle : t.SecondarySurface;
                using (var path = Theme.CreateRoundedPath(pillRect, pillH / 2))
                using (var fill = new SolidBrush(pillBg))
                    g.FillPath(fill, path);

                int dot = D(6);
                float alpha = active ? (0.5f + 0.5f * MathF.Sin(_pulse)) : (warnOnly ? 0.9f : 0.55f);
                var fg = active ? t.Primary : warnOnly ? t.Warning : t.TextMuted;
                using (var db = new SolidBrush(Color.FromArgb((int)(255 * alpha), fg)))
                    g.FillEllipse(db, pillRect.X + D(8), pillRect.Y + (pillH - dot) / 2, dot, dot);
                TextRenderer.DrawText(g, badgeText, _owner._fMicroBold,
                    new Rectangle(pillRect.X + D(8) + dot + D(5), pillRect.Y, bw + D(2), pillH), fg, tf);
            }

            // Bottom hairline
            using var line = new Pen(t.Border, 1f);
            g.DrawLine(line, 0, Height - 1, Width, Height - 1);
        }
    }

    private enum CaptionKind { Pin, Min, Max, Close }

    private sealed class CaptionIconButton : Button
    {
        private readonly CaptionKind _kind;
        private bool _hover, _active, _altGlyph;

        internal bool Active { get => _active; set { if (_active != value) { _active = value; Invalidate(); } } }
        internal bool AltGlyph { get => _altGlyph; set { if (_altGlyph != value) { _altGlyph = value; Invalidate(); } } }

        internal CaptionIconButton(CaptionKind kind)
        {
            _kind = kind;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            TabStop = false;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var t = Theme.Current;
            float sc = Math.Max(96, DeviceDpi) / 96f;
            int rad = Math.Max(1, (int)Math.Round(7 * sc));

            g.Clear(Parent?.BackColor ?? t.Surface);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Color? bg = null;
            if (_kind == CaptionKind.Close && _hover) bg = t.Danger;
            else if (_kind == CaptionKind.Pin && _active) bg = _hover ? t.PrimarySubtleStrong : t.PrimarySubtle;
            else if (_hover) bg = t.SidebarHover;

            if (bg.HasValue)
            {
                using var path = Theme.CreateRoundedPath(new Rectangle(0, 0, Width - 1, Height - 1), rad);
                using var b = new SolidBrush(bg.Value);
                g.FillPath(b, path);
            }

            var ink = _kind == CaptionKind.Close && _hover ? Color.White
                : _kind == CaptionKind.Pin && _active ? t.Primary
                : _hover ? t.TextPrimary : t.TextSecondary;

            var sv = g.Save();
            g.TranslateTransform(Width / 2f, Height / 2f);
            g.ScaleTransform(sc, sc);
            using var pen = new Pen(ink, 1.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };

            if (_kind == CaptionKind.Pin)
            {
                // Exact Lucide pin icon matching HTML SVG
                float ps = 14f / 24f;
                g.ScaleTransform(ps, ps);
                g.TranslateTransform(-12f, -12f);
                using var p = new GraphicsPath();
                p.AddPolygon([
                    new PointF(8f, 3.5f), new PointF(16f, 3.5f),
                    new PointF(15f, 6f), new PointF(15f, 10.7f),
                    new PointF(19f, 14.5f), new PointF(19f, 16f),
                    new PointF(5f, 16f), new PointF(5f, 14.5f),
                    new PointF(9f, 10.7f), new PointF(9f, 6f)
                ]);
                if (_active)
                {
                    using var fill = new SolidBrush(ink);
                    g.FillPath(fill, p);
                }
                using var pinPen = new Pen(ink, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawPath(pinPen, p);
                g.DrawLine(pinPen, 12f, 16f, 12f, 22f);
            }
            else if (_kind == CaptionKind.Min)
            {
                if (_altGlyph)
                {
                    // Expand chevron down
                    g.DrawLines(pen, [new PointF(-4f, -1.5f), new PointF(0f, 2.5f), new PointF(4f, -1.5f)]);
                }
                else
                {
                    g.DrawLine(pen, -4.5f, 0f, 4.5f, 0f);
                }
            }
            else if (_kind == CaptionKind.Max)
            {
                if (!_altGlyph) g.DrawRectangle(pen, -4.2f, -4.2f, 8.4f, 8.4f);
                else
                {
                    g.DrawLines(pen, [new PointF(-2f, -4.5f), new PointF(4.5f, -4.5f), new PointF(4.5f, 2f)]);
                    g.DrawRectangle(pen, -4.5f, -2f, 6.5f, 6.5f);
                }
            }
            else
            {
                g.DrawLine(pen, -3.8f, -3.8f, 3.8f, 3.8f);
                g.DrawLine(pen, 3.8f, -3.8f, -3.8f, 3.8f);
            }
            g.Restore(sv);
        }
    }

    // Live counter strip (active / indexed / pending + rate).
    private sealed class MetricsStripControl : Control
    {
        private readonly IndexingDetailsPopup _owner;
        private readonly Rectangle[] _hitRects = new Rectangle[3];
        private int _hoverIdx = -1;
        private int _activeCount;
        private long _doneCount, _pendingCount;
        private double _rate;
        private bool _running;

        internal event Action<int>? JumpTab;

        internal MetricsStripControl(IndexingDetailsPopup owner)
        {
            _owner = owner;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
        }

        internal void ApplyTheme() { BackColor = Theme.Current.Background; Invalidate(); }

        internal void UpdateMetrics(int active, long done, long pending, double rate, bool running)
        {
            if (_activeCount == active && _doneCount == done && _pendingCount == pending &&
                Math.Abs(_rate - rate) < 0.05 && _running == running) return;
            _activeCount = active; _doneCount = done; _pendingCount = pending; _rate = rate; _running = running;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = -1;
            for (int i = 0; i < 3; i++) if (_hitRects[i].Contains(e.Location)) { idx = i; break; }
            if (idx != _hoverIdx) { _hoverIdx = idx; Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverIdx != -1) { _hoverIdx = -1; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            for (int i = 0; i < 3; i++)
                if (_hitRects[i].Contains(e.Location)) { JumpTab?.Invoke(i); return; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (_owner._fSmall == null) return;
            var g = e.Graphics;
            var t = Theme.Current;
            int D(int n) => _owner.D(n);

            g.Clear(t.Background);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var card = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = Theme.CreateRoundedPath(card, D(10)))
            using (var bg = new SolidBrush(t.Surface))
            using (var pen = new Pen(t.Border, 1f))
            {
                g.FillPath(bg, path);
                g.DrawPath(pen, path);
            }

            const TextFormatFlags tfLeft = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            const TextFormatFlags tfRight = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

            int doneMinW = _doneCount >= 100_000 ? D(70) : D(42);
            (Color Dot, string Label, string Value, int MinValW)[] items =
            [
                (t.Primary, L10n.T("正在建立", "Indexing"), _activeCount.ToString("N0"), D(26)),
                (t.Success, L10n.T("已建立索引", "Indexed"), _doneCount.ToString("N0"), doneMinW),
                (t.Warning, L10n.T("未建立索引", "Pending"), _pendingCount.ToString("N0"), D(30)),
            ];

            int x = D(10);
            int dot = D(7);
            int itemH = Height - D(10);
            int itemY = D(5);

            for (int i = 0; i < 3; i++)
            {
                var (dotColor, label, val, minW) = items[i];
                int lw = TextRenderer.MeasureText(g, label, _owner._fSmall, new Size(int.MaxValue, Height), tfLeft).Width;
                int vw = Math.Max(minW, TextRenderer.MeasureText(g, val, _owner._fMonoBold, new Size(int.MaxValue, Height), tfRight).Width + D(2));
                int w = D(6) + dot + D(7) + lw + D(7) + vw + D(6);
                var hit = _hitRects[i] = new Rectangle(x, itemY, w, itemH);

                if (_hoverIdx == i)
                {
                    using var hp = Theme.CreateRoundedPath(hit, D(6));
                    using var hb = new SolidBrush(t.SurfaceHover);
                    g.FillPath(hb, hp);
                }

                using (var db = new SolidBrush(dotColor))
                    g.FillEllipse(db, x + D(6), (Height - dot) / 2, dot, dot);
                int lx = x + D(6) + dot + D(7);
                TextRenderer.DrawText(g, label, _owner._fSmall, new Rectangle(lx, 0, lw + D(2), Height), t.TextSecondary, tfLeft);
                TextRenderer.DrawText(g, val, _owner._fMonoBold, new Rectangle(lx + lw + D(7), 0, vw, Height), t.TextPrimary, tfRight);

                x += w + D(8);
                if (i < 2)
                {
                    using var div = new Pen(t.Border, 1f);
                    g.DrawLine(div, x, (Height - D(16)) / 2, x, (Height + D(16)) / 2);
                    x += D(9);
                }
            }

            // Right speed indicator
            string rateUnit = L10n.T("项/秒", "items/s");
            string rateText = _running && _rate > 0
                ? (_rate >= 100 ? $"{_rate:N0} {rateUnit}" : $"{_rate:0.0} {rateUnit}")
                : (_running ? L10n.T("处理中…", "Working…") : L10n.T("空闲", "Idle"));
            int rw = TextRenderer.MeasureText(g, rateText, _owner._fMonoBold, new Size(int.MaxValue, Height), tfRight).Width;
            if (Width - D(14) - rw > x)
            {
                TextRenderer.DrawText(g, rateText, _owner._fMonoBold,
                    new Rectangle(Width - D(12) - rw - D(4), 0, rw + D(4), Height),
                    _running ? t.Primary : t.TextMuted, tfRight);
            }
        }
    }

    // Tab bar, filter box, and OCR-only toggle.
    private sealed class TabsToolbarControl : Control
    {
        private readonly IndexingDetailsPopup _owner;
        private readonly TextBox _filterBox;
        private readonly OcrChipButton _ocrChip;
        private readonly Rectangle[] _tabRects = new Rectangle[3];
        private int _selectedTab;
        private int _hoverTab = -1;
        private int _activeCount;
        private long _doneCount, _pendingCount;
        private bool _filterFocused;
        private Rectangle _filterFrameRect;

        // High-FPS time-based smooth sliding underline state (120-144 FPS Quartic Ease-Out)
        private const double SlideDurationMs = 175.0;
        private float _indLeft, _indWidth, _indStartLeft, _indStartWidth, _indTargetLeft, _indTargetWidth;
        private long _indStartTicks;
        private bool _indInit, _indAnimating;

        internal bool IsIndicatorAnimating => _indAnimating;
        internal event Action<int>? TabSelected;
        internal event Action<string>? FilterChanged;
        internal event Action<bool>? OcrOnlyToggled;

        internal int SelectedTab
        {
            get => _selectedTab;
            set
            {
                if (_selectedTab == value) return;
                _selectedTab = value;
                SyncIndicatorTarget(animate: true);
                Invalidate();
            }
        }

        internal TabsToolbarControl(IndexingDetailsPopup owner)
        {
            _owner = owner;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            _filterBox = new TextBox
            {
                BorderStyle = BorderStyle.None,
                PlaceholderText = L10n.T("筛选文件名或路径…", "Filter name or path…"),
            };
            _filterBox.TextChanged += (_, _) => FilterChanged?.Invoke(_filterBox.Text);
            _filterBox.GotFocus += (_, _) => { _filterFocused = true; LayoutRightTools(); Invalidate(); };
            _filterBox.LostFocus += (_, _) => { _filterFocused = false; LayoutRightTools(); Invalidate(); };

            _ocrChip = new OcrChipButton(owner);
            _ocrChip.Click += (_, _) =>
            {
                _ocrChip.Active = !_ocrChip.Active;
                OcrOnlyToggled?.Invoke(_ocrChip.Active);
            };
            owner._tips.SetToolTip(_ocrChip, L10n.T("仅显示需要 OCR 识别的文件", "Show OCR files only"));

            Controls.AddRange([_filterBox, _ocrChip]);
        }

        internal void ApplyTheme()
        {
            var t = Theme.Current;
            BackColor = t.Background;
            _filterBox.BackColor = t.Surface;
            _filterBox.ForeColor = t.TextPrimary;
            _filterBox.Font = _owner._fSmall;
            _ocrChip.ApplyTheme();
            LayoutRightTools();
            Invalidate(true);
        }

        internal void UpdateCounts(int active, long done, long pending)
        {
            if (_activeCount == active && _doneCount == done && _pendingCount == pending) return;
            _activeCount = active; _doneCount = done; _pendingCount = pending;
            ComputeTabRects();
            SyncIndicatorTarget(animate: false);
            LayoutRightTools();
            Invalidate();
        }

        internal bool StepIndicator(bool forcePaint = false)
        {
            if (!_indInit || !_indAnimating) return false;
            double elapsedMs = Stopwatch.GetElapsedTime(_indStartTicks).TotalMilliseconds;
            float t = (float)Math.Clamp(elapsedMs / SlideDurationMs, 0.0, 1.0);
            // Smooth quartic ease-out: instant responsive departure, velvety landing
            float ease = 1f - MathF.Pow(1f - t, 4f);
            _indLeft = _indStartLeft + (_indTargetLeft - _indStartLeft) * ease;
            _indWidth = _indStartWidth + (_indTargetWidth - _indStartWidth) * ease;
            if (t >= 1f)
            {
                _indLeft = _indTargetLeft;
                _indWidth = _indTargetWidth;
                _indAnimating = false;
            }
            int stripH = Math.Max(3, _owner.D(3));
            Invalidate(new Rectangle(0, Height - stripH, Width, stripH));
            if (forcePaint && IsHandleCreated) Update();
            return _indAnimating;
        }

        private void ComputeTabRects()
        {
            int D(int n) => _owner.D(n);
            const TextFormatFlags tf = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            string[] labels = [L10n.T("正在建立索引", "Indexing"), L10n.T("已建立索引", "Indexed"), L10n.T("未建立索引", "Pending")];
            string[] cnts = [_activeCount.ToString("N0"), _doneCount.ToString("N0"), _pendingCount.ToString("N0")];
            int x = 0;
            for (int i = 0; i < 3; i++)
            {
                int tw = TextRenderer.MeasureText(labels[i], _owner._fBodySemi, Size.Empty, tf).Width;
                int cw = Math.Max(D(22), TextRenderer.MeasureText(cnts[i], _owner._fMonoSmall, Size.Empty, tf).Width + D(12));
                int w = D(10) + tw + D(6) + cw + D(10);
                _tabRects[i] = new Rectangle(x, 0, w, Height - 1);
                x += w + D(4);
            }
        }

        private void SyncIndicatorTarget(bool animate = false)
        {
            if (_tabRects[_selectedTab].Width <= 0) ComputeTabRects();
            var r = _tabRects[_selectedTab];
            if (r.Width <= 0) return;
            if (!_indInit)
            {
                _indInit = true;
                _indLeft = _indStartLeft = _indTargetLeft = r.Left;
                _indWidth = _indStartWidth = _indTargetWidth = r.Width;
                _indAnimating = false;
                return;
            }
            if (animate && (MathF.Abs(r.Left - _indLeft) > 0.5f || MathF.Abs(r.Width - _indWidth) > 0.5f))
            {
                _indStartLeft = _indLeft;
                _indStartWidth = _indWidth;
                _indTargetLeft = r.Left;
                _indTargetWidth = r.Width;
                _indStartTicks = Stopwatch.GetTimestamp();
                _indAnimating = true;
            }
            else if (!_indAnimating)
            {
                _indLeft = _indStartLeft = _indTargetLeft = r.Left;
                _indWidth = _indStartWidth = _indTargetWidth = r.Width;
            }
            else
            {
                _indTargetLeft = r.Left;
                _indTargetWidth = r.Width;
            }
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (_owner._fSmall == null) return;
            ComputeTabRects();
            SyncIndicatorTarget(animate: false);
            LayoutRightTools();
        }

        private void LayoutRightTools()
        {
            int D(int n) => _owner.D(n);
            int h = D(25);
            int y = Math.Max(0, Height - D(6) - h);
            int chipW = _ocrChip.PreferredWidth;
            int chipX = Width - chipW;
            _ocrChip.SetBounds(chipX, y, chipW, h);

            int tabsRight = _tabRects[2].Right + D(8);
            int wantW = D(_filterFocused ? 172 : 146);
            int avail = chipX - D(6) - tabsRight;
            if (avail < D(52))
            {
                _filterFrameRect = Rectangle.Empty;
                _filterBox.Visible = false;
                return;
            }
            int fw = Math.Min(wantW, avail);
            int fx = chipX - D(6) - fw;
            _filterFrameRect = new Rectangle(fx, y, fw, h);

            int iconPad = D(22);
            int tbH = Math.Min(h - D(4), _filterBox.PreferredHeight);
            _filterBox.Visible = true;
            _filterBox.SetBounds(fx + iconPad, y + (h - tbH) / 2, Math.Max(10, fw - iconPad - D(7)), tbH);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = -1;
            for (int i = 0; i < 3; i++) if (_tabRects[i].Contains(e.Location)) { h = i; break; }
            if (h != _hoverTab)
            {
                _hoverTab = h;
                Cursor = h >= 0 ? Cursors.Hand : (_filterFrameRect.Contains(e.Location) ? Cursors.IBeam : Cursors.Default);
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverTab != -1) { _hoverTab = -1; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (_filterFrameRect.Contains(e.Location)) { _filterBox.Focus(); return; }
            for (int i = 0; i < 3; i++)
                if (_tabRects[i].Contains(e.Location)) { TabSelected?.Invoke(i); return; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (_owner._fSmall == null) return;
            var g = e.Graphics;
            var t = Theme.Current;
            int D(int n) => _owner.D(n);
            float sc = Math.Max(96, DeviceDpi) / 96f;

            g.Clear(t.Background);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // Bottom hairline
            using (var border = new Pen(t.Border, 1f))
                g.DrawLine(border, 0, Height - 1, Width, Height - 1);

            const TextFormatFlags tfLeft = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            const TextFormatFlags tfCenter = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            string[] labels = [L10n.T("正在建立索引", "Indexing"), L10n.T("已建立索引", "Indexed"), L10n.T("未建立索引", "Pending")];
            string[] cnts = [_activeCount.ToString("N0"), _doneCount.ToString("N0"), _pendingCount.ToString("N0")];

            for (int i = 0; i < 3; i++)
            {
                var r = _tabRects[i];
                bool active = i == _selectedTab;
                var font = active ? _owner._fBodySemi : _owner._fBody;
                var ink = active ? t.Primary : (_hoverTab == i ? t.TextPrimary : t.TextSecondary);
                int tw = TextRenderer.MeasureText(g, labels[i], _owner._fBodySemi, Size.Empty, tfLeft).Width;
                TextRenderer.DrawText(g, labels[i], font, new Rectangle(r.X + D(10), 0, tw + D(2), Height - D(2)), ink, tfLeft);

                int cw = Math.Max(D(22), TextRenderer.MeasureText(g, cnts[i], _owner._fMonoSmall, Size.Empty, tfLeft).Width + D(12));
                int ch = D(18);
                var pill = new Rectangle(r.X + D(10) + tw + D(6), (Height - D(2) - ch) / 2, cw, ch);
                using (var pp = Theme.CreateRoundedPath(pill, ch / 2))
                using (var pb = new SolidBrush(active ? t.PrimarySubtle : t.SecondarySurface))
                    g.FillPath(pb, pp);
                TextRenderer.DrawText(g, cnts[i], _owner._fMonoSmall, pill, active ? t.Primary : t.TextSecondary, tfCenter);
            }

            // Smooth animated 2px underline indicator
            if (_indInit && _indWidth > 2f)
            {
                int ih = Math.Max(2, D(2));
                using var indBrush = new SolidBrush(t.Primary);
                g.FillRectangle(indBrush, _indLeft, Height - ih, _indWidth, ih);
            }

            // Compact filter input frame + magnifying glass icon
            if (_filterFrameRect.Width > 10)
            {
                var fr = new Rectangle(_filterFrameRect.X, _filterFrameRect.Y, _filterFrameRect.Width - 1, _filterFrameRect.Height - 1);
                using (var path = Theme.CreateRoundedPath(fr, D(7)))
                using (var bg = new SolidBrush(t.Surface))
                using (var pen = new Pen(_filterFocused ? t.BorderFocus : t.Border, 1f))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(pen, path);
                }
                // Search icon
                var sv = g.Save();
                g.TranslateTransform(fr.X + D(7), fr.Y + (fr.Height - 11f * sc) / 2f);
                g.ScaleTransform(sc, sc);
                using var sp = new Pen(t.TextMuted, 1.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawEllipse(sp, 0.5f, 0.5f, 7.2f, 7.2f);
                g.DrawLine(sp, 6.8f, 6.8f, 10.2f, 10.2f);
                g.Restore(sv);
            }
        }
    }

    private sealed class OcrChipButton : Button
    {
        private readonly IndexingDetailsPopup _owner;
        private bool _hover, _active;
        internal bool Active { get => _active; set { if (_active != value) { _active = value; Invalidate(); } } }

        internal int PreferredWidth
        {
            get
            {
                if (_owner._fSmallBold == null) return _owner.D(74);
                int tw = TextRenderer.MeasureText(Text, _owner._fSmallBold, Size.Empty,
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
                return Math.Max(_owner.D(68), _owner.D(7) + _owner.D(11) + _owner.D(5) + tw + _owner.D(10));
            }
        }

        internal OcrChipButton(IndexingDetailsPopup owner)
        {
            _owner = owner;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            Text = L10n.T("仅 OCR", "OCR only");
            AccessibleName = Text;
        }

        internal void ApplyTheme() { Invalidate(); }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (_owner._fSmall == null) return;
            var g = e.Graphics;
            var t = Theme.Current;
            int D(int n) => _owner.D(n);
            float sc = Math.Max(96, DeviceDpi) / 96f;

            g.Clear(Parent?.BackColor ?? t.Background);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            var fill = _active ? t.PrimarySubtle : (_hover ? t.SurfaceHover : t.Surface);
            var edge = _active ? t.Primary : t.Border;
            var ink = _active ? t.Primary : (_hover ? t.TextPrimary : t.TextSecondary);
            using (var path = Theme.CreateRoundedPath(r, D(7)))
            using (var bg = new SolidBrush(fill))
            using (var pen = new Pen(edge, 1f))
            {
                g.FillPath(bg, path);
                g.DrawPath(pen, path);
            }

            // Scan-frame icon and OCR filter label.
            int ix = D(8);
            float sz = 11f * sc;
            DrawScanGlyph(g, ix, (Height - sz) / 2f, sz, ink);
            TextRenderer.DrawText(g, Text, _active ? _owner._fSmallBold : _owner._fSmall,
                new Rectangle(ix + D(15), 0, Math.Max(10, Width - ix - D(18)), Height), ink,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
    }

    internal static void DrawScanGlyph(Graphics g, float x, float y, float size, Color color)
    {
        var sv = g.Save();
        g.TranslateTransform(x, y);
        g.ScaleTransform(size / 16f, size / 16f);
        using var pen = new Pen(color, 1.65f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLines(pen, [new PointF(2.5f, 5.5f), new PointF(2.5f, 2.5f), new PointF(5.5f, 2.5f)]);
        g.DrawLines(pen, [new PointF(10.5f, 2.5f), new PointF(13.5f, 2.5f), new PointF(13.5f, 5.5f)]);
        g.DrawLines(pen, [new PointF(13.5f, 10.5f), new PointF(13.5f, 13.5f), new PointF(10.5f, 13.5f)]);
        g.DrawLines(pen, [new PointF(5.5f, 13.5f), new PointF(2.5f, 13.5f), new PointF(2.5f, 10.5f)]);
        g.DrawLine(pen, 5f, 8f, 11f, 8f);
        g.Restore(sv);
    }

    // Virtualized file list with custom scrollbar.
    private sealed class VirtualFileListControl : Control
    {
        private readonly IndexingDetailsPopup _owner;
        private List<IndexingDetailItem> _items = [];
        private int _tab;
        private long _selectedId = -1;
        private int _hoverRow = -1;
        private int _scrollY;
        private float _spinAngle;
        private long _lastSpinTicks;
        private int _tipRow = -1;
        private bool _sbHover, _sbDrag;
        private int _sbDragStartY, _sbDragStartScroll;

        // Bottom "Load more" pagination footer state for Tab 2 (Done)
        private bool _hasLoadMore, _loadMoreOcrOnly, _loadingMore;
        private int _loadedCount;
        private long _grandTotal;
        private Rectangle _loadMoreBtn1, _loadMoreBtn5;
        private int _hoverLoadBtn; // 0=none, 1=+1000, 2=+5000

        // Collapse animation for completed rows leaving the active tab.
        private sealed class ExitingRow
        {
            public required IndexingDetailItem Item;
            public int SlotIndex;
            public long StartTicks;
            public double DurationMs;
        }
        private readonly List<ExitingRow> _exiting = new(6);
        internal bool HasActiveMotion => _exiting.Count > 0;

        internal IReadOnlyList<IndexingDetailItem> CurrentItems => _items;
        internal event Action<IndexingDetailItem?>? SelectionChanged;
        internal event Action<IndexingDetailItem>? ItemActivated;
        internal event Action<IndexingDetailItem, Point>? ItemContextRequested;
        internal event Action<int>? LoadMoreRequested;

        private int HeaderH => _owner.D(30);
        private int RowH => _owner.D(36);
        private int LoadMoreRowH => _owner.D(44);
        private int ScrollGutter => _owner.D(11);
        private int BodyH => Math.Max(1, Height - HeaderH - 2);
        private int TotalContentH => _items.Count * RowH + (_hasLoadMore && _items.Count > 0 ? LoadMoreRowH : 0);
        private int MaxScroll => Math.Max(0, TotalContentH - BodyH);
        private bool NeedScroll => MaxScroll > 0;

        internal void SetLoadMoreState(bool hasMore, int loadedCount, long grandTotal, bool ocrOnly, bool loading)
        {
            if (_hasLoadMore == hasMore && _loadedCount == loadedCount && _grandTotal == grandTotal &&
                _loadMoreOcrOnly == ocrOnly && _loadingMore == loading) return;
            _hasLoadMore = hasMore;
            _loadedCount = loadedCount;
            _grandTotal = grandTotal;
            _loadMoreOcrOnly = ocrOnly;
            _loadingMore = loading;
            _scrollY = Math.Clamp(_scrollY, 0, MaxScroll);
            InvalidateBody();
        }

        internal VirtualFileListControl(IndexingDetailsPopup owner)
        {
            _owner = owner;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        }

        internal void ApplyTheme()
        {
            BackColor = Theme.Current.Surface;
            Invalidate();
        }

        internal void SetItems(int tab, List<IndexingDetailItem> items, bool resetScroll)
        {
            var prevItems = _items;
            int prevTab = _tab;
            int oldCount = _items.Count;
            _tab = tab;
            _items = items;

            // Queue collapse animations for items that just left the active tab.
            if (tab == TabActive && prevTab == TabActive && !resetScroll && prevItems.Count > 0)
            {
                var nextKeys = new HashSet<string>(items.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var ni in items) nextKeys.Add(ni.Key);
                var existingExitKeys = new HashSet<string>(_exiting.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var ex in _exiting) existingExitKeys.Add(ex.Item.Key);

                long now = Stopwatch.GetTimestamp();
                int scanLimit = Math.Min(prevItems.Count, 12);
                int newlyExited = 0;
                for (int i = 0; i < scanLimit; i++)
                {
                    var oldItem = prevItems[i];
                    if (nextKeys.Contains(oldItem.Key) || !existingExitKeys.Add(oldItem.Key)) continue;
                    newlyExited++;
                }
                // Snappier duration when bursting multiple completions so the stream stays brisk and never lags behind!
                double durMs = newlyExited >= 3 ? 72.0 : 95.0;
                int slot = 0;
                for (int i = 0; i < scanLimit && _exiting.Count < 4; i++)
                {
                    var oldItem = prevItems[i];
                    if (nextKeys.Contains(oldItem.Key)) continue;
                    bool already = false;
                    foreach (var ex in _exiting) if (string.Equals(ex.Item.Key, oldItem.Key, StringComparison.OrdinalIgnoreCase)) { already = true; break; }
                    if (already) continue;
                    _exiting.Add(new ExitingRow
                    {
                        Item = oldItem,
                        SlotIndex = Math.Min(slot, items.Count),
                        StartTicks = now,
                        DurationMs = durMs,
                    });
                    slot++;
                }
                if (items.Count == 0 && _exiting.Count == 0) _scrollY = 0;
            }
            else if (tab != TabActive || resetScroll)
            {
                _exiting.Clear();
            }

            if (resetScroll) _scrollY = 0;
            _scrollY = Math.Clamp(_scrollY, 0, MaxScroll);

            // Keep selection valid if still present
            IndexingDetailItem? sel = null;
            if (_selectedId >= 0)
            {
                foreach (var it in _items) if (it.Id == _selectedId) { sel = it; break; }
            }
            if (tab != TabActive && sel == null && _items.Count > 0 && resetScroll)
            {
                sel = _items[0];
                _selectedId = sel.Id;
                SelectionChanged?.Invoke(sel);
            }
            else if (sel != null)
            {
                SelectionChanged?.Invoke(sel);
            }
            else if (oldCount > 0 && _items.Count == 0)
            {
                _selectedId = -1;
                SelectionChanged?.Invoke(null);
            }

            InvalidateBody();
        }

        internal bool StepVanishMotion(bool forcePaint = false)
        {
            if (_exiting.Count == 0) return false;
            long now = Stopwatch.GetTimestamp();
            for (int i = _exiting.Count - 1; i >= 0; i--)
            {
                double elapsed = Stopwatch.GetElapsedTime(_exiting[i].StartTicks, now).TotalMilliseconds;
                if (elapsed >= _exiting[i].DurationMs)
                    _exiting.RemoveAt(i);
            }
            // Keep spinner rotating in sync during high-FPS vanish frames too
            if (_items.Count > 0 && _items[0].IsProcessing)
            {
                double dt = _lastSpinTicks == 0 ? 0.008 : Math.Clamp(Stopwatch.GetElapsedTime(_lastSpinTicks, now).TotalSeconds, 0.003, 0.05);
                _lastSpinTicks = now;
                _spinAngle = (_spinAngle + (float)(440.0 * dt)) % 360f;
            }
            InvalidateBody();
            if (forcePaint && IsHandleCreated) Update();
            return _exiting.Count > 0;
        }

        internal void StepSpinner()
        {
            if (_items.Count == 0 || !_items[0].IsProcessing) { _lastSpinTicks = 0; return; }
            long now = Stopwatch.GetTimestamp();
            double dt = _lastSpinTicks == 0 ? 0.016 : Math.Clamp(Stopwatch.GetElapsedTime(_lastSpinTicks, now).TotalSeconds, 0.004, 0.05);
            _lastSpinTicks = now;
            _spinAngle = (_spinAngle + (float)(420.0 * dt)) % 360f;
            int activeVisible = 0;
            while (activeVisible < _items.Count && _items[activeVisible].IsProcessing) activeVisible++;
            if (activeVisible == 0) return;
            int top = HeaderH + 1 - _scrollY;
            int h = activeVisible * RowH;
            if (top + h > HeaderH && top < Height)
                Invalidate(new Rectangle(1, Math.Max(HeaderH + 1, top), _owner.D(34), Math.Min(Height - HeaderH, h + RowH)));
        }

        private void InvalidateBody()
        {
            Invalidate(new Rectangle(1, HeaderH + 1, Math.Max(1, Width - 2), Math.Max(1, Height - HeaderH - 2)));
        }

        private Rectangle ThumbRect()
        {
            if (!NeedScroll) return Rectangle.Empty;
            int D(int n) => _owner.D(n);
            int pad = D(3);
            int trackTop = HeaderH + 1 + pad;
            int trackH = Math.Max(1, BodyH - pad * 2);
            int totalH = Math.Max(1, TotalContentH);
            int thumbH = Math.Max(D(28), (int)Math.Round((double)BodyH / totalH * trackH));
            int travel = Math.Max(1, trackH - thumbH);
            int thumbY = trackTop + (int)Math.Round((double)_scrollY / MaxScroll * travel);
            int thumbW = D(7);
            return new Rectangle(Width - D(3) - thumbW, thumbY, thumbW, thumbH);
        }

        private bool IsInScrollArea(Point pt) => NeedScroll && pt.Y > HeaderH && pt.X >= Width - ScrollGutter - _owner.D(2);

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            _scrollY = Math.Clamp(_scrollY, 0, MaxScroll);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!NeedScroll) return;
            int delta = -(e.Delta / 120) * RowH * 3;
            int next = Math.Clamp(_scrollY + delta, 0, MaxScroll);
            if (next != _scrollY)
            {
                _scrollY = next;
                InvalidateBody();
            }
        }

        private int RowAt(int y)
        {
            if (y <= HeaderH || y >= Height - 1) return -1;
            int idx = (y - HeaderH - 1 + _scrollY) / RowH;
            return idx >= 0 && idx < _items.Count ? idx : -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_sbDrag && NeedScroll)
            {
                int trackH = Math.Max(1, BodyH - _owner.D(6));
                int thumbH = ThumbRect().Height;
                int travel = Math.Max(1, trackH - thumbH);
                int dy = e.Y - _sbDragStartY;
                int next = Math.Clamp(_sbDragStartScroll + (int)Math.Round(dy * (double)MaxScroll / travel), 0, MaxScroll);
                if (next != _scrollY) { _scrollY = next; InvalidateBody(); }
                return;
            }
            bool overSb = IsInScrollArea(e.Location);
            if (overSb != _sbHover) { _sbHover = overSb; InvalidateBody(); }
            int hoverBtn = 0;
            if (!overSb && _hasLoadMore && !_loadingMore)
            {
                if (_loadMoreBtn1.Contains(e.Location)) hoverBtn = 1;
                else if (_loadMoreBtn5.Contains(e.Location)) hoverBtn = 2;
            }
            if (hoverBtn != _hoverLoadBtn)
            {
                _hoverLoadBtn = hoverBtn;
                Cursor = hoverBtn != 0 ? Cursors.Hand : Cursors.Default;
                InvalidateBody();
            }
            int row = overSb || hoverBtn != 0 ? -1 : RowAt(e.Y);
            if (row != _hoverRow)
            {
                _hoverRow = row;
                InvalidateBody();
            }
            if (row != _tipRow)
            {
                _tipRow = row;
                if (row >= 0 && row < _items.Count)
                {
                    var it = _items[row];
                    _owner._tips.SetToolTip(this, $"{it.FullPath}\n{FormatBytes(it.Size)} · {it.Note}");
                }
                else
                {
                    _owner._tips.SetToolTip(this, string.Empty);
                }
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverRow != -1 || _sbHover || _hoverLoadBtn != 0)
            {
                _hoverRow = -1; _sbHover = false; _hoverLoadBtn = 0; Cursor = Cursors.Default;
                InvalidateBody();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button == MouseButtons.Left && IsInScrollArea(e.Location))
            {
                var tr = ThumbRect();
                if (tr.Contains(e.Location))
                {
                    _sbDrag = true;
                    _sbDragStartY = e.Y;
                    _sbDragStartScroll = _scrollY;
                    Capture = true;
                }
                else
                {
                    int trackTop = HeaderH + 1 + _owner.D(3);
                    int trackH = Math.Max(1, BodyH - _owner.D(6));
                    double frac = Math.Clamp((e.Y - trackTop - tr.Height / 2.0) / Math.Max(1, trackH - tr.Height), 0, 1);
                    _scrollY = (int)Math.Round(frac * MaxScroll);
                    InvalidateBody();
                }
                return;
            }
            if (e.Button == MouseButtons.Left && _hasLoadMore && !_loadingMore)
            {
                if (_loadMoreBtn1.Contains(e.Location)) { LoadMoreRequested?.Invoke(1000); return; }
                if (_loadMoreBtn5.Contains(e.Location)) { LoadMoreRequested?.Invoke(5000); return; }
            }
            int row = RowAt(e.Y);
            if (row < 0) return;
            var item = _items[row];
            if (_selectedId != item.Id)
            {
                _selectedId = item.Id;
                SelectionChanged?.Invoke(item);
                InvalidateBody();
            }
            if (e.Button == MouseButtons.Right)
                ItemContextRequested?.Invoke(item, PointToScreen(e.Location));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_sbDrag) { _sbDrag = false; Capture = false; InvalidateBody(); }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left || IsInScrollArea(e.Location)) return;
            int row = RowAt(e.Y);
            if (row >= 0) ItemActivated?.Invoke(_items[row]);
        }

        protected override bool IsInputKey(Keys keyData) =>
            keyData is Keys.Up or Keys.Down or Keys.PageUp or Keys.PageDown or Keys.Home or Keys.End or Keys.Enter || base.IsInputKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (_items.Count == 0) return;
            int cur = -1;
            for (int i = 0; i < _items.Count; i++) if (_items[i].Id == _selectedId) { cur = i; break; }
            int next = cur;
            if (e.KeyCode == Keys.Down) next = Math.Min(_items.Count - 1, cur + 1);
            else if (e.KeyCode == Keys.Up) next = Math.Max(0, cur <= 0 ? 0 : cur - 1);
            else if (e.KeyCode == Keys.Home) next = 0;
            else if (e.KeyCode == Keys.End) next = _items.Count - 1;
            else if (e.KeyCode == Keys.PageDown) next = Math.Min(_items.Count - 1, Math.Max(0, cur) + Math.Max(1, BodyH / RowH));
            else if (e.KeyCode == Keys.PageUp) next = Math.Max(0, cur - Math.Max(1, BodyH / RowH));
            else if (e.KeyCode == Keys.Enter && cur >= 0) { ItemActivated?.Invoke(_items[cur]); e.Handled = true; return; }
            else return;

            e.Handled = true;
            if (next != cur && next >= 0 && next < _items.Count)
            {
                _selectedId = _items[next].Id;
                SelectionChanged?.Invoke(_items[next]);
                EnsureVisible(next);
                InvalidateBody();
            }
        }

        private void EnsureVisible(int idx)
        {
            int top = idx * RowH, bottom = top + RowH;
            if (top < _scrollY) _scrollY = top;
            else if (bottom > _scrollY + BodyH) _scrollY = bottom - BodyH;
            _scrollY = Math.Clamp(_scrollY, 0, MaxScroll);
        }

        private (int c0, int c1, int c2, int c3, int c4, int w0, int w1, int w2, int w3, int w4) Columns(int contentW)
        {
            int D(int n) => _owner.D(n);
            int padL = D(8), padR = D(8);
            int w0 = D(28), w3 = D(78), w4 = D(102);
            int flex = Math.Max(D(150), contentW - padL - padR - w0 - w3 - w4);
            int w1 = Math.Max(D(135), (int)Math.Round(flex * (1.35 / 2.85)));
            int w2 = Math.Max(D(75), flex - w1);
            int c0 = padL, c1 = c0 + w0, c2 = c1 + w1, c3 = c2 + w2, c4 = c3 + w3;
            return (c0, c1, c2, c3, c4, w0, w1, w2, w3, w4);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (_owner._fSmall == null) return;
            var g = e.Graphics;
            var t = Theme.Current;
            int D(int n) => _owner.D(n);
            float sc = Math.Max(96, DeviceDpi) / 96f;

            g.Clear(t.Background);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var cardRect = new Rectangle(0, 0, Width - 1, Height - 1);
            int radius = D(10);
            using var clipPath = Theme.CreateRoundedPath(cardRect, radius);
            var outerState = g.Save();
            g.SetClip(clipPath, CombineMode.Intersect);

            using (var bg = new SolidBrush(t.Surface))
                g.FillRectangle(bg, ClientRectangle);

            int contentW = Width - (NeedScroll ? ScrollGutter : 0);
            var (c0, c1, c2, c3, c4, w0, w1, w2, w3, w4) = Columns(contentW);

            const TextFormatFlags tfL = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping;
            const TextFormatFlags tfNoClip = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping;
            const TextFormatFlags tfR = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping;
            const TextFormatFlags tfC = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping;

            // Body viewport (strictly clipped below HeaderH; header itself is painted last so zero bleed is possible)
            var bodyState = g.Save();
            var bodyClip = new Rectangle(1, HeaderH + 1, Math.Max(1, Width - 2), BodyH);
            g.SetClip(bodyClip, CombineMode.Intersect);

            if (_items.Count == 0 && _exiting.Count == 0)
            {
                string empty = _loadingMore ? L10n.T("正在从索引库加载文件…", "Loading files from index…")
                    : _tab == TabActive ? L10n.T("当前没有正在建立索引的文件", "No files are currently being indexed")
                    : _tab == TabPending ? L10n.T("所有文件均已完成识别", "All files have been indexed")
                    : L10n.T("暂无匹配项", "No matching items");
                TextRenderer.DrawText(g, empty, _owner._fBody, bodyClip, t.TextMuted, tfC);
            }
            else
            {
                // Collapse offset for completed rows leaving the active tab.
                int exitOffsetY = 0;
                if (_tab == TabActive && _exiting.Count > 0)
                {
                    long nowTicks = Stopwatch.GetTimestamp();
                    int curY = HeaderH + 1 - _scrollY;
                    foreach (var ex in _exiting)
                    {
                        double elapsed = Stopwatch.GetElapsedTime(ex.StartTicks, nowTicks).TotalMilliseconds;
                        float prog = (float)Math.Clamp(elapsed / ex.DurationMs, 0.0, 1.0);
                        float ease = 1f - MathF.Pow(1f - prog, 3f); // Crisp cubic ease-out
                        int eh = Math.Max(0, (int)Math.Round(RowH * (1f - ease)));
                        if (eh <= 1) continue;
                        float fade = Math.Clamp(1f - ease * 1.15f, 0f, 1f);
                        int dx = (int)Math.Round(14f * sc * ease);
                        var exRect = new Rectangle(0, curY, Width, eh);
                        if (exRect.IntersectsWith(bodyClip))
                        {
                            var exClip = g.Save();
                            g.SetClip(exRect, CombineMode.Intersect);
                            var flashBg = Blend(t.Surface, Blend(t.PrimarySubtle, t.SuccessSubtle, ease), fade * 0.85f);
                            using (var rb = new SolidBrush(flashBg)) g.FillRectangle(rb, exRect);
                            int midY = curY + eh / 2;
                            var checkCol = Blend(t.Surface, t.Success, fade);
                            using (var ck = new Pen(checkCol, 1.85f * sc) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                            {
                                int cx0 = c0 + w0 / 2 + dx;
                                g.DrawLines(ck, [new PointF(cx0 - 4.0f * sc, midY + 0.3f * sc), new PointF(cx0 - 1.0f * sc, midY + 3.2f * sc), new PointF(cx0 + 4.2f * sc, midY - 2.8f * sc)]);
                            }
                            var fadeInk = Blend(t.Surface, t.TextPrimary, fade);
                            var fadeSub = Blend(t.Surface, t.TextSecondary, fade);
                            TextRenderer.DrawText(g, ex.Item.Name, _owner._fBody,
                                new Rectangle(c1 + D(39) + dx, curY, Math.Max(10, w1 - D(45)), eh), fadeInk, tfL);
                            TextRenderer.DrawText(g, ex.Item.Dir, _owner._fSmall,
                                new Rectangle(c2 + dx, curY, Math.Max(10, w2 - D(10)), eh), fadeSub, tfL);
                            g.Restore(exClip);
                        }
                        curY += eh;
                        exitOffsetY += eh;
                    }
                }

                int first = Math.Max(0, (_scrollY - exitOffsetY) / RowH);
                int last = Math.Min(_items.Count - 1, (_scrollY - exitOffsetY + bodyClip.Height) / RowH + 1);

                for (int i = first; i <= last; i++)
                {
                    var it = _items[i];
                    int ry = HeaderH + 1 + exitOffsetY + i * RowH - _scrollY;
                    var rowRect = new Rectangle(0, ry, Width, RowH);
                    if (!rowRect.IntersectsWith(e.ClipRectangle)) continue;

                    bool selected = it.Id == _selectedId;
                    bool processing = _tab == TabActive && it.IsProcessing;
                    bool hovered = i == _hoverRow;

                    // On Tab 1, active rows writing into the index use the prominent "selected" highlight
                    // (PrimarySubtle + solid 3px left primary bar + spinning blue ring, NO text).
                    Color rowBg = processing ? (hovered ? t.PrimarySubtleStrong : t.PrimarySubtle)
                        : selected ? t.PrimarySubtle
                        : hovered ? t.SurfaceHover
                        : t.Surface;
                    if (rowBg != t.Surface)
                    {
                        using var rb = new SolidBrush(rowBg);
                        g.FillRectangle(rb, rowRect);
                    }

                    if (processing)
                    {
                        using var sep = new Pen(Color.FromArgb(36, t.Primary), 1f);
                        g.DrawLine(sep, D(4), ry + RowH - 1, Width - D(4), ry + RowH - 1);
                    }

                    if (selected || processing)
                    {
                        int inset = processing ? D(2) : D(3);
                        using var ab = new SolidBrush(t.Primary);
                        g.FillRectangle(ab, 1, ry + inset, D(3), Math.Max(2, RowH - inset * 2));
                    }

                    // Col 0: Pure graphic state marker (NO text!)
                    int cx = c0 + w0 / 2, cy = ry + RowH / 2;
                    if (processing)
                    {
                        float r = 6f * sc;
                        using var track = new Pen(Color.FromArgb(64, t.Primary), 2.1f * sc);
                        g.DrawEllipse(track, cx - r, cy - r, r * 2, r * 2);
                        using var arc = new Pen(t.Primary, 2.1f * sc) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                        g.DrawArc(arc, cx - r, cy - r, r * 2, r * 2, _spinAngle, 105f);
                    }
                    else if (_tab == TabDone)
                    {
                        using var ck = new Pen(Color.FromArgb(210, t.Success), 1.85f * sc) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                        g.DrawLines(ck, [new PointF(cx - 4.2f * sc, cy + 0.3f * sc), new PointF(cx - 1.1f * sc, cy + 3.4f * sc), new PointF(cx + 4.4f * sc, cy - 3.0f * sc)]);
                    }
                    else
                    {
                        int d = D(6);
                        using var qd = new SolidBrush(it.IsFailed ? t.Warning : t.BorderStrong);
                        g.FillEllipse(qd, cx - d / 2, cy - d / 2, d, d);
                    }

                    // Col 1: Ext badge (32x18 rounded 5px) + file name
                    int bw = D(32), bh = D(18);
                    var badgeRect = new Rectangle(c1, ry + (RowH - bh) / 2, bw, bh);
                    var (bbg, bfg) = BadgeColors(it.Ext, t);
                    bool onBlueRow = processing || selected;
                    using (var bp = Theme.CreateRoundedPath(badgeRect, D(5)))
                    using (var bb = new SolidBrush(onBlueRow && bbg == t.PrimarySubtle ? t.Surface : bbg))
                    {
                        g.FillPath(bb, bp);
                        if (onBlueRow && bbg == t.PrimarySubtle)
                        {
                            using var bpen = new Pen(Color.FromArgb(72, bfg), 1f);
                            g.DrawPath(bpen, bp);
                        }
                    }
                    string extLabel = it.Ext.Length > 4 ? it.Ext[..4] : (it.Ext.Length == 0 ? "FILE" : it.Ext);
                    TextRenderer.DrawText(g, extLabel, _owner._fMicroBold, badgeRect, bfg, tfC);

                    int nx = c1 + bw + D(7);
                    TextRenderer.DrawText(g, it.Name, processing ? _owner._fBodySemi : _owner._fBody,
                        new Rectangle(nx, ry, Math.Max(10, c1 + w1 - nx - D(8)), RowH), t.TextPrimary, tfL);

                    // Col 2: Directory path
                    TextRenderer.DrawText(g, it.Dir, _owner._fSmall,
                        new Rectangle(c2, ry, Math.Max(10, w2 - D(10)), RowH), t.TextSecondary, tfL);

                    // Col 3: File size (amber bold when > 24 MB)
                    bool large = it.Size > ContentFormats.LargeImageScaleThreshold;
                    TextRenderer.DrawText(g, FormatBytes(it.Size), large ? _owner._fMonoBold : _owner._fMono,
                        new Rectangle(c3, ry, Math.Max(10, w3 - D(10)), RowH), large ? t.Warning : t.TextSecondary, tfR);

                    // Col 4: Clear, unambiguous OCR / Failure badge
                    bool completedRow = _tab == TabDone;
                    if (it.IsFailed)
                    {
                        string tagText = string.IsNullOrEmpty(it.FailReason) ? L10n.T("无法解码", "Invalid") : it.FailReason;
                        int tw = TextRenderer.MeasureText(g, tagText, _owner._fMicroBold, Size.Empty, tfNoClip).Width;
                        int pillW = Math.Min(w4 - D(2), tw + D(12));
                        int pillH = D(19);
                        var tr = new Rectangle(c4 + (w4 - pillW) / 2, ry + (RowH - pillH) / 2, pillW, pillH);
                        using (var tp = Theme.CreateRoundedPath(tr, D(5)))
                        using (var tb = new SolidBrush(t.DangerSubtle))
                            g.FillPath(tb, tp);
                        TextRenderer.DrawText(g, tagText, _owner._fMicroBold, tr, t.Danger, tfC);
                    }
                    else if (it.Ocr == IndexingOcrKind.None)
                    {
                        TextRenderer.DrawText(g, "—", _owner._fSmall, new Rectangle(c4, ry, w4, RowH), t.TextMuted, tfC);
                    }
                    else
                    {
                        bool scale = it.Ocr == IndexingOcrKind.ScaleOcr;
                        string tagText = completedRow
                            ? (scale ? L10n.T("已缩放 OCR", "Scaled OCR") : L10n.T("已 OCR", "OCR done"))
                            : (scale ? L10n.T("缩放 OCR", "Scale OCR") : L10n.T("需要 OCR", "OCR"));
                        var tagBg = completedRow ? t.SuccessSubtle : (scale ? t.WarningSubtle : t.PrimarySubtle);
                        var tagFg = completedRow ? t.Success : (scale ? t.Warning : t.Primary);
                        bool contrastPill = (processing || selected) && tagBg == t.PrimarySubtle;
                        int tw = TextRenderer.MeasureText(g, tagText, _owner._fMicroBold, Size.Empty, tfNoClip).Width;
                        int iconSz = D(10);
                        int pillW = Math.Min(w4 - D(2), D(5) + iconSz + D(4) + tw + D(5));
                        int pillH = D(19);
                        var tr = new Rectangle(c4 + (w4 - pillW) / 2, ry + (RowH - pillH) / 2, pillW, pillH);
                        using (var tp = Theme.CreateRoundedPath(tr, D(5)))
                        using (var tb = new SolidBrush(contrastPill ? t.Surface : tagBg))
                        {
                            g.FillPath(tb, tp);
                            if (contrastPill)
                            {
                                using var tpen = new Pen(Color.FromArgb(72, tagFg), 1f);
                                g.DrawPath(tpen, tp);
                            }
                        }
                        DrawScanGlyph(g, tr.X + D(5), tr.Y + (pillH - iconSz) / 2f, iconSz, tagFg);
                        TextRenderer.DrawText(g, tagText, _owner._fMicroBold,
                            new Rectangle(tr.X + D(5) + iconSz + D(4), tr.Y, tw + D(4), pillH), tagFg, tfNoClip);
                    }
                }

                // Bottom interactive "Load more" row when scrolling to bottom of Done tab
                _loadMoreBtn1 = _loadMoreBtn5 = Rectangle.Empty;
                if (_hasLoadMore && _items.Count > 0)
                {
                    int fy = HeaderH + 1 + _items.Count * RowH - _scrollY;
                    if (fy < Height && fy + LoadMoreRowH > HeaderH)
                    {
                        using (var topSep = new Pen(t.Border, 1f))
                            g.DrawLine(topSep, D(10), fy, contentW - D(10), fy);
                        long remaining = Math.Max(0, _grandTotal - _loadedCount);
                        string info = _loadingMore
                            ? L10n.T("正在从索引库加载更多文件…", "Loading more files…")
                            : _loadMoreOcrOnly
                                ? L10n.T($"已加载 {_loadedCount:N0} 项 OCR 文件 · 点击加载更多", $"Loaded {_loadedCount:N0} OCR files")
                                : L10n.T($"已加载 {_loadedCount:N0} / {_grandTotal:N0} 项（剩余 {remaining:N0} 项）",
                                    $"Loaded {_loadedCount:N0} / {_grandTotal:N0}");
                        int btnH = D(25);
                        int btnY = fy + (LoadMoreRowH - btnH) / 2;
                        int rightX = contentW - D(12);

                        if (!_loadingMore)
                        {
                            string t5 = L10n.T("+5,000 项", "+5,000");
                            int w5 = TextRenderer.MeasureText(g, t5, _owner._fSmall, Size.Empty, tfNoClip).Width + D(16);
                            _loadMoreBtn5 = new Rectangle(rightX - w5, btnY, w5, btnH);
                            rightX = _loadMoreBtn5.Left - D(6);

                            string t1 = L10n.T("加载更多 (+1,000)", "Load +1,000");
                            int w1Btn = TextRenderer.MeasureText(g, t1, _owner._fSmallBold, Size.Empty, tfNoClip).Width + D(18);
                            _loadMoreBtn1 = new Rectangle(rightX - w1Btn, btnY, w1Btn, btnH);
                            rightX = _loadMoreBtn1.Left - D(10);

                            using (var p1 = Theme.CreateRoundedPath(_loadMoreBtn1, D(6)))
                            using (var b1 = new SolidBrush(_hoverLoadBtn == 1 ? t.PrimarySubtleStrong : t.PrimarySubtle))
                                g.FillPath(b1, p1);
                            TextRenderer.DrawText(g, t1, _owner._fSmallBold, _loadMoreBtn1, t.Primary, tfC);

                            using (var p5 = Theme.CreateRoundedPath(_loadMoreBtn5, D(6)))
                            using (var b5 = new SolidBrush(_hoverLoadBtn == 2 ? t.SurfaceHover : t.SecondarySurface))
                            using (var pen5 = new Pen(t.Border, 1f))
                            {
                                g.FillPath(b5, p5);
                                g.DrawPath(pen5, p5);
                            }
                            TextRenderer.DrawText(g, t5, _owner._fSmall, _loadMoreBtn5, t.TextSecondary, tfC);
                        }

                        TextRenderer.DrawText(g, info, _owner._fSmall,
                            new Rectangle(D(14), fy, Math.Max(40, rightX - D(14)), LoadMoreRowH), t.TextSecondary, tfL);
                    }
                }

                // Sleek 7px rounded pill scrollbar thumb (exact 1:1 match with HTML CSS scrollbar)
                if (NeedScroll)
                {
                    var thumb = ThumbRect();
                    int alpha = _sbDrag || _sbHover ? 150 : 92;
                    using var tp = Theme.CreateRoundedPath(thumb, Math.Max(2, thumb.Width / 2));
                    using var tb = new SolidBrush(Color.FromArgb(alpha, t.TextMuted));
                    g.FillPath(tb, tp);
                }
            }

            // Paint opaque Header bar LAST inside clipPath so scrolled rows can NEVER bleed over header text
            g.Restore(bodyState);
            using (var hbg = new SolidBrush(t.HeaderSurface))
                g.FillRectangle(hbg, 0, 0, Width, HeaderH);
            using (var hline = new Pen(t.Border, 1f))
                g.DrawLine(hline, 0, HeaderH, Width, HeaderH);
            TextRenderer.DrawText(g, L10n.T("文件名称", "File name"), _owner._fSmallBold, new Rectangle(c1, 0, w1, HeaderH), t.TextSecondary, tfL);
            TextRenderer.DrawText(g, L10n.T("所处位置", "Location"), _owner._fSmallBold, new Rectangle(c2, 0, w2, HeaderH), t.TextSecondary, tfL);
            TextRenderer.DrawText(g, L10n.T("大小", "Size"), _owner._fSmallBold, new Rectangle(c3, 0, w3 - D(10), HeaderH), t.TextSecondary, tfR);
            TextRenderer.DrawText(g, "OCR", _owner._fSmallBold, new Rectangle(c4, 0, w4, HeaderH), t.TextSecondary, tfC);

            g.Restore(outerState);
            using var edge = new Pen(t.Border, 1f);
            g.DrawPath(edge, clipPath);
        }

        private static (Color Bg, Color Fg) BadgeColors(string ext, Theme t)
        {
            if (ContentFormats.ImageExts.Contains(ext)) return (t.PrimarySubtle, t.Primary);
            if (ext is "TXT" or "MD" or "CSV" or "YAML" or "YML" or "JSON" or "LOG" or "INI") return (t.SuccessSubtle, t.Success);
            return (t.WarningSubtle, t.Warning);
        }
    }

    // Footer status hint and quick action buttons.
    private sealed class FooterBarControl : Control
    {
        private readonly IndexingDetailsPopup _owner;
        private readonly GhostFootButton _openFile, _openDir, _export;
        private string _hint;
        private string? _tempHint;
        private long _tempUntil;

        internal event Action? OpenFileClicked, OpenDirClicked, ExportClicked;

        internal FooterBarControl(IndexingDetailsPopup owner)
        {
            _owner = owner;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            _hint = DefaultHint;
            _openFile = new GhostFootButton(owner, L10n.T("打开文件", "Open file")) { Enabled = false };
            _openDir = new GhostFootButton(owner, L10n.T("打开位置", "Open folder")) { Enabled = false };
            _export = new GhostFootButton(owner, L10n.T("导出清单", "Export"));
            _openFile.Click += (_, _) => OpenFileClicked?.Invoke();
            _openDir.Click += (_, _) => OpenDirClicked?.Invoke();
            _export.Click += (_, _) => ExportClicked?.Invoke();
            Controls.AddRange([_openFile, _openDir, _export]);
        }

        private static string DefaultHint => L10n.T(
            "双击打开文件 · 右键查看更多操作 · 「正在建立」顶部实时刷新，「已建立 / 未建立」均在尾部更新不抖动",
            "Double-click to open · Right-click for actions · Active updates top; Indexed/Pending update tail");

        internal void ApplyTheme() { BackColor = Theme.Current.Background; Invalidate(true); }

        internal void SetSelected(IndexingDetailItem? item)
        {
            _openFile.Enabled = _openDir.Enabled = item != null;
            _hint = item != null
                ? L10n.T($"已选：{item.Name}（{FormatBytes(item.Size)}）· 双击打开 · 右键更多操作",
                    $"Selected: {item.Name} ({FormatBytes(item.Size)}) · Double-click to open")
                : DefaultHint;
            Invalidate();
        }

        internal void ShowTempHint(string text)
        {
            _tempHint = text;
            _tempUntil = Environment.TickCount64 + 2600;
            Invalidate();
        }

        internal void CheckTempExpiry()
        {
            if (_tempHint != null && Environment.TickCount64 >= _tempUntil)
            {
                _tempHint = null;
                Invalidate();
            }
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (_owner._fSmall == null) return;
            int D(int n) => _owner.D(n);
            int h = D(24), y = (Height - h) / 2, gap = D(4);
            int x = Width - D(14);
            foreach (var b in new[] { _export, _openDir, _openFile })
            {
                int w = b.MeasureWidth();
                x -= w;
                b.SetBounds(x, y, w, h);
                x -= gap;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (_owner._fSmall == null) return;
            var g = e.Graphics;
            var t = Theme.Current;
            int D(int n) => _owner.D(n);
            g.Clear(t.Background);
            string text = _tempHint != null && Environment.TickCount64 < _tempUntil ? _tempHint : _hint;
            int right = _openFile.Left - D(10);
            if (right > D(24))
            {
                TextRenderer.DrawText(g, text, _owner._fSmall,
                    new Rectangle(D(12), 0, right - D(12), Height),
                    _tempHint != null && Environment.TickCount64 < _tempUntil ? t.Primary : t.TextSecondary,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }
    }

    private sealed class GhostFootButton : Button
    {
        private readonly IndexingDetailsPopup _owner;
        private bool _hover;

        internal GhostFootButton(IndexingDetailsPopup owner, string text)
        {
            _owner = owner;
            Text = text;
            AccessibleName = text;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            UseMnemonic = false;
        }

        internal int MeasureWidth() =>
            TextRenderer.MeasureText(Text, _owner._fSmall, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width + _owner.D(16);

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (_owner._fSmall == null) return;
            var g = e.Graphics;
            var t = Theme.Current;
            g.Clear(Parent?.BackColor ?? t.Background);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (Enabled && _hover)
            {
                using var path = Theme.CreateRoundedPath(new Rectangle(0, 0, Width - 1, Height - 1), _owner.D(6));
                using var bg = new SolidBrush(t.SurfaceHover);
                g.FillPath(bg, path);
            }
            var ink = !Enabled ? Color.FromArgb(105, t.TextSecondary) : (_hover ? t.TextPrimary : t.TextSecondary);
            TextRenderer.DrawText(g, Text, _owner._fSmall, ClientRectangle, ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
    }
}
